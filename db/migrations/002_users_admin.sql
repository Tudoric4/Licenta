/*
    Migration 002 - user administration (list, enable/disable, password reset, unlock) and
    per-user preferences (language, theme).
    Contract: docs/auth.md, section "Administrarea utilizatorilor și preferințe (Pasul 2)".
    Target: SQL Server 2019+ (Express). Requires migration 001.

    Runs in the current database. Batches are separated by GO on its own line; the runner
    (db/setup.ps1, test fixtures) executes all batches on one connection inside one
    transaction, so this file contains no BEGIN TRAN / COMMIT of its own.

    Security model: unchanged from 001 (see its header).
    - The client is untrusted. Every authorization decision is taken here: the caller's role
      is read from its session (internal.tvf_ValidSession), never received from the client.
    - The new procedures are in schema app, so the existing GRANT EXECUTE ON SCHEMA::app TO
      licenta_app covers them. The helper internal.usp_Session_RequireAdmin and the table
      dbo.UserPreferences get no grant: they are reached only through ownership chaining.
    - No dynamic SQL.
    - Parameters never reach a query. Every app.* procedure copies its parameters into local
      variables in its first DECLAREs (the session token and the proof only as SHA2_256
      hashes; the proof format check is a plain expression there), and from then on only the
      locals are used. Local variables are not sniffed, so no secret lands in a plan. No
      statement uses OPTION (RECOMPILE), which would embed local values in the plan.
    - EnumerationSecret is never copied into a variable here: throttle keys are computed
      inside the query that reads dbo.AuthSettings.
    - Nothing is written for a caller without a valid session (no audit row, no table
      growth). A valid session without the Admin role writes at most one UnauthorizedCall row
      per minute, as in usp_Users_Create. dbo.UserPreferences has at most one row per account.

    Lock order (extends the rule of 001: a throttle row is always locked first):
    LoginThrottle row of the target account, then the dbo.Users rows of the caller and the
    target in ascending UserId order, then dbo.Sessions. Login and own-password change lock
    the throttle row first as well, so none of them can deadlock against the procedures here.
*/

IF OBJECT_ID(N'dbo.SchemaVersion', N'U') IS NULL
    THROW 50000, N'Migration 002 requires migration 001, which has not been applied to this database.', 1;
IF NOT EXISTS (SELECT 1 FROM dbo.SchemaVersion WHERE Version = 1)
    THROW 50000, N'Migration 002 requires migration 001, which has not been applied to this database.', 1;
IF EXISTS (SELECT 1 FROM dbo.SchemaVersion WHERE Version >= 2)
    THROW 50000, N'Migration 002 has already been applied to this database.', 1;
GO

/* ------------------------------------------------------------------------------------------
   Schema changes
------------------------------------------------------------------------------------------ */

ALTER TABLE dbo.AuthAudit DROP CONSTRAINT CK_AuthAudit_EventType;
GO
-- WITH CHECK (the default): existing rows are validated against the new list too.
ALTER TABLE dbo.AuthAudit WITH CHECK ADD CONSTRAINT CK_AuthAudit_EventType CHECK (EventType IN
    ('LoginSucceeded', 'LoginFailed', 'LoginThrottled', 'Logout',
     'FirstAdminCreated', 'UserCreated', 'PasswordChanged', 'UnauthorizedCall',
     'UserDeactivated', 'UserActivated', 'PasswordReset', 'UserUnlocked'));
GO

-- At most one row per account (the primary key is the account), so the table cannot grow
-- beyond dbo.Users. A row is written only through app.usp_Preferences_Set, for the account of
-- a valid session.
CREATE TABLE dbo.UserPreferences
(
    UserId    int           NOT NULL CONSTRAINT PK_UserPreferences PRIMARY KEY
                                     CONSTRAINT FK_UserPreferences_Users REFERENCES dbo.Users (UserId),
    Language  varchar(5)    COLLATE Latin1_General_100_BIN2 NOT NULL
                            -- DATALENGTH = LEN rejects trailing spaces, which '=' and IN ignore.
                            CONSTRAINT CK_UserPreferences_Language CHECK (Language IN ('en', 'ro') AND DATALENGTH(Language) = LEN(Language)),
    Theme     varchar(10)   COLLATE Latin1_General_100_BIN2 NOT NULL
                            CONSTRAINT CK_UserPreferences_Theme CHECK (Theme IN ('Light', 'Dark') AND DATALENGTH(Theme) = LEN(Theme)),
    UpdatedAt datetime2(3)  NOT NULL
);
GO

/* ------------------------------------------------------------------------------------------
   internal: admin check
------------------------------------------------------------------------------------------ */

-- Sets @ActorId / @ActorKey to the session's user only if the session is valid and its role
-- is Admin (and then touches LastSeenAt); otherwise both are NULL. For a valid session with
-- another role it writes UnauthorizedCall, at most once per actor per minute, exactly like
-- app.usp_Users_Create. No valid session: nothing is written.
-- Takes the hash of the token, never the token. Runs its own short transaction, so it must be
-- called outside any transaction (a ROLLBACK here would end the caller's as well).
CREATE PROCEDURE internal.usp_Session_RequireAdmin
    @TokenHash binary(32),
    @Now       datetime2(3),
    @ActorId   int OUTPUT,
    @ActorKey  varchar(50) OUTPUT
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    -- Parameters -> locals, as in the app procedures.
    DECLARE @Hash binary(32) = @TokenHash;
    DECLARE @At datetime2(3) = @Now;

    SET @ActorId = NULL;
    SET @ActorKey = NULL;

    IF @@TRANCOUNT > 0
        THROW 50001, N'internal.usp_Session_RequireAdmin must run outside a transaction.', 1;

    DECLARE @UserId int, @Key varchar(50), @Role varchar(20), @SessionId bigint;
    SELECT @UserId = UserId, @Key = UsernameKey, @Role = Role, @SessionId = SessionId
    FROM internal.tvf_ValidSession(@Hash, @At);

    -- No valid session: nothing ties the call to an account, so nothing is logged.
    IF @UserId IS NULL
        RETURN;

    IF @Role COLLATE Latin1_General_100_BIN2 <> 'Admin'
    BEGIN
        -- Valid session, wrong role: at most one audit row per actor per minute. The check
        -- and the insert are serialized per actor by the range lock on IX_AuthAudit_Actor_Event.
        BEGIN TRY
            BEGIN TRANSACTION;
            IF NOT EXISTS (SELECT 1 FROM dbo.AuthAudit WITH (UPDLOCK, HOLDLOCK)
                           WHERE ActorUserId = @UserId
                             AND EventType = 'UnauthorizedCall'
                             AND OccurredAt > DATEADD(minute, -1, @At))
                INSERT INTO dbo.AuthAudit (OccurredAt, EventType, UsernameKey, ActorUserId)
                VALUES (@At, 'UnauthorizedCall', @Key, @UserId);
            COMMIT TRANSACTION;
        END TRY
        BEGIN CATCH
            IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
            THROW;
        END CATCH;

        RETURN;
    END;

    UPDATE dbo.Sessions SET LastSeenAt = @At WHERE SessionId = @SessionId;

    SET @ActorId = @UserId;
    SET @ActorKey = @Key;
END;
GO

/* ------------------------------------------------------------------------------------------
   app: user administration (Admin only)
   Check order: authorization (1), input validity (4), own account (3), existence (2).
------------------------------------------------------------------------------------------ */

CREATE PROCEDURE app.usp_Users_List
    @SessionToken binary(32)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    -- Parameters -> locals. No statement below uses a parameter.
    DECLARE @TokenHash binary(32) = CAST(HASHBYTES('SHA2_256', @SessionToken) AS binary(32));

    DECLARE @Now datetime2(3) = SYSUTCDATETIME();

    DECLARE @ActorId int, @ActorKey varchar(50);
    EXEC internal.usp_Session_RequireAdmin @TokenHash, @Now, @ActorId OUTPUT, @ActorKey OUTPUT;

    IF @ActorId IS NULL
    BEGIN
        SELECT CAST(1 AS tinyint) AS Status;
        RETURN;
    END;

    SELECT CAST(0 AS tinyint) AS Status;

    -- The throttle key is computed in the query, so EnumerationSecret never lands in a
    -- variable or a result. The pause is reported only while it lasts.
    SELECT u.UserId, u.Username, u.Role, u.IsActive, u.CreatedAt, u.LastLoginAt,
           CAST(CASE WHEN t.LockoutEnd > @Now THEN internal.ufn_SecondsUntil(@Now, t.LockoutEnd) END AS int) AS PausedSeconds
    FROM dbo.Users AS u
    JOIN dbo.AuthSettings AS a ON a.SettingsId = 1
    LEFT JOIN dbo.LoginThrottle AS t
        ON t.ThrottleKey = CAST(HASHBYTES('SHA2_256', a.EnumerationSecret + CAST(u.UsernameKey AS varbinary(50))) AS binary(32))
    ORDER BY u.UsernameKey;
END;
GO

CREATE PROCEDURE app.usp_Users_SetActive
    @SessionToken binary(32),
    @UserId       int,
    @IsActive     bit
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    -- Parameters -> locals. No statement below uses a parameter.
    DECLARE @TokenHash binary(32) = CAST(HASHBYTES('SHA2_256', @SessionToken) AS binary(32));
    DECLARE @TargetId int = @UserId;
    DECLARE @NewActive bit = @IsActive;

    DECLARE @Now datetime2(3) = SYSUTCDATETIME();

    DECLARE @ActorId int, @ActorKey varchar(50);
    EXEC internal.usp_Session_RequireAdmin @TokenHash, @Now, @ActorId OUTPUT, @ActorKey OUTPUT;

    IF @ActorId IS NULL
    BEGIN
        SELECT CAST(1 AS tinyint) AS Status;
        RETURN;
    END;

    IF @TargetId IS NULL OR @NewActive IS NULL
    BEGIN
        SELECT CAST(4 AS tinyint) AS Status;
        RETURN;
    END;

    -- An Admin cannot disable (or re-enable) their own account: there is always an active Admin.
    IF @TargetId = @ActorId
    BEGIN
        SELECT CAST(3 AS tinyint) AS Status;
        RETURN;
    END;

    DECLARE @TargetKey varchar(50), @TargetThrottleKey binary(32);
    SELECT @TargetKey = u.UsernameKey,
           @TargetThrottleKey = CAST(HASHBYTES('SHA2_256', a.EnumerationSecret + CAST(u.UsernameKey AS varbinary(50))) AS binary(32))
    FROM dbo.Users AS u
    JOIN dbo.AuthSettings AS a ON a.SettingsId = 1
    WHERE u.UserId = @TargetId;

    IF @TargetKey IS NULL
    BEGIN
        SELECT CAST(2 AS tinyint) AS Status;
        RETURN;
    END;

    DECLARE @LowId int = CASE WHEN @ActorId < @TargetId THEN @ActorId ELSE @TargetId END;
    DECLARE @HighId int = CASE WHEN @ActorId < @TargetId THEN @TargetId ELSE @ActorId END;
    DECLARE @Status tinyint, @Locked bit, @StillAdmin bit = 0, @CurrentActive bit;

    BEGIN TRY
        BEGIN TRANSACTION;

        -- Lock order (header): target's throttle key, then Users rows by ascending UserId.
        SELECT @Locked = 1 FROM dbo.LoginThrottle WITH (UPDLOCK, HOLDLOCK) WHERE ThrottleKey = @TargetThrottleKey;
        SELECT @Locked = 1 FROM dbo.Users WITH (UPDLOCK, HOLDLOCK) WHERE UserId = @LowId;
        SELECT @Locked = 1 FROM dbo.Users WITH (UPDLOCK, HOLDLOCK) WHERE UserId = @HighId;

        -- Re-check under the locks that the caller is still an active Admin with a valid
        -- session: two Admins disabling each other at the same moment cannot both succeed.
        SELECT @StillAdmin = 1
        FROM internal.tvf_ValidSession(@TokenHash, @Now)
        WHERE UserId = @ActorId AND Role = 'Admin';

        SELECT @CurrentActive = IsActive FROM dbo.Users WHERE UserId = @TargetId;

        IF @StillAdmin = 0
            SET @Status = 1;
        ELSE IF @CurrentActive IS NULL
            SET @Status = 2;
        ELSE IF @CurrentActive = @NewActive
            SET @Status = 0;   -- already so: nothing is written
        ELSE
        BEGIN
            UPDATE dbo.Users SET IsActive = @NewActive WHERE UserId = @TargetId;

            -- Disabling ends the sessions for good: a later re-enable does not revive them.
            IF @NewActive = 0
                UPDATE dbo.Sessions SET RevokedAt = @Now WHERE UserId = @TargetId AND RevokedAt IS NULL;

            INSERT INTO dbo.AuthAudit (OccurredAt, EventType, UsernameKey, UserId, ActorUserId)
            VALUES (@Now, CASE WHEN @NewActive = 1 THEN 'UserActivated' ELSE 'UserDeactivated' END,
                    @TargetKey, @TargetId, @ActorId);
            SET @Status = 0;
        END;

        COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH;

    SELECT @Status AS Status;
END;
GO

CREATE PROCEDURE app.usp_Users_ResetPassword
    @SessionToken binary(32),
    @UserId       int,
    @Salt         varchar(29),
    @Proof        varchar(100)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    -- Parameters -> locals. No statement below uses a parameter.
    DECLARE @TokenHash binary(32) = CAST(HASHBYTES('SHA2_256', @SessionToken) AS binary(32));
    DECLARE @TargetId int = @UserId;
    DECLARE @NewSalt varchar(29) = @Salt;
    DECLARE @ProofHash binary(32) = CAST(HASHBYTES('SHA2_256', @Proof) AS binary(32));
    -- Proof format: 60 characters, starts with the salt, then 31 BCrypt base64 characters.
    DECLARE @ProofFormatOk bit = CASE
        WHEN DATALENGTH(@Proof) = 60 AND DATALENGTH(@Salt) = 29
         AND CAST(LEFT(@Proof, 29) AS varbinary(29)) = CAST(@Salt AS varbinary(29))
         AND SUBSTRING(@Proof, 30, 31) COLLATE Latin1_General_100_BIN2 LIKE REPLICATE(CAST('[./A-Za-z0-9]' AS varchar(max)), 31)
        THEN 1 ELSE 0 END;

    DECLARE @Now datetime2(3) = SYSUTCDATETIME();

    DECLARE @ActorId int, @ActorKey varchar(50);
    EXEC internal.usp_Session_RequireAdmin @TokenHash, @Now, @ActorId OUTPUT, @ActorKey OUTPUT;

    IF @ActorId IS NULL
    BEGIN
        SELECT CAST(1 AS tinyint) AS Status;
        RETURN;
    END;

    DECLARE @Factor tinyint;
    SELECT @Factor = BcryptWorkFactor FROM dbo.AuthSettings WHERE SettingsId = 1;

    -- Same salt and proof rules as for a new account: the cost must be exactly BcryptWorkFactor.
    IF @TargetId IS NULL OR internal.ufn_IsValidSalt(@NewSalt, @Factor) = 0 OR @ProofFormatOk = 0
    BEGIN
        SELECT CAST(4 AS tinyint) AS Status;
        RETURN;
    END;

    -- The own password changes only through usp_Users_SetOwnPassword, which needs the current
    -- password: a stolen token is not enough.
    IF @TargetId = @ActorId
    BEGIN
        SELECT CAST(3 AS tinyint) AS Status;
        RETURN;
    END;

    DECLARE @TargetKey varchar(50), @TargetThrottleKey binary(32);
    SELECT @TargetKey = u.UsernameKey,
           @TargetThrottleKey = CAST(HASHBYTES('SHA2_256', a.EnumerationSecret + CAST(u.UsernameKey AS varbinary(50))) AS binary(32))
    FROM dbo.Users AS u
    JOIN dbo.AuthSettings AS a ON a.SettingsId = 1
    WHERE u.UserId = @TargetId;

    IF @TargetKey IS NULL
    BEGIN
        SELECT CAST(2 AS tinyint) AS Status;
        RETURN;
    END;

    DECLARE @LowId int = CASE WHEN @ActorId < @TargetId THEN @ActorId ELSE @TargetId END;
    DECLARE @HighId int = CASE WHEN @ActorId < @TargetId THEN @TargetId ELSE @ActorId END;
    DECLARE @Status tinyint, @Locked bit, @StillAdmin bit = 0, @TargetExists bit = 0;

    BEGIN TRY
        BEGIN TRANSACTION;

        -- Lock order (header): target's throttle key, then Users rows by ascending UserId.
        SELECT @Locked = 1 FROM dbo.LoginThrottle WITH (UPDLOCK, HOLDLOCK) WHERE ThrottleKey = @TargetThrottleKey;
        SELECT @Locked = 1 FROM dbo.Users WITH (UPDLOCK, HOLDLOCK) WHERE UserId = @LowId;
        SELECT @Locked = 1 FROM dbo.Users WITH (UPDLOCK, HOLDLOCK) WHERE UserId = @HighId;

        -- Re-check under the locks that the caller is still an active Admin with a valid session.
        SELECT @StillAdmin = 1
        FROM internal.tvf_ValidSession(@TokenHash, @Now)
        WHERE UserId = @ActorId AND Role = 'Admin';

        SELECT @TargetExists = 1 FROM dbo.Users WHERE UserId = @TargetId;

        IF @StillAdmin = 0
            SET @Status = 1;
        ELSE IF @TargetExists = 0
            SET @Status = 2;
        ELSE
        BEGIN
            -- Works for a disabled account too; it stays disabled.
            UPDATE dbo.Users
            SET PasswordSalt = @NewSalt, PasswordVerifier = @ProofHash, PasswordChangedAt = @Now
            WHERE UserId = @TargetId;

            -- Every session of the target ends; the counter and pause of its name are cleared.
            UPDATE dbo.Sessions SET RevokedAt = @Now WHERE UserId = @TargetId AND RevokedAt IS NULL;

            DELETE FROM dbo.LoginThrottle WHERE ThrottleKey = @TargetThrottleKey;

            INSERT INTO dbo.AuthAudit (OccurredAt, EventType, UsernameKey, UserId, ActorUserId)
            VALUES (@Now, 'PasswordReset', @TargetKey, @TargetId, @ActorId);
            SET @Status = 0;
        END;

        COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH;

    SELECT @Status AS Status;
END;
GO

CREATE PROCEDURE app.usp_Users_Unlock
    @SessionToken binary(32),
    @UserId       int
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    -- Parameters -> locals. No statement below uses a parameter.
    DECLARE @TokenHash binary(32) = CAST(HASHBYTES('SHA2_256', @SessionToken) AS binary(32));
    DECLARE @TargetId int = @UserId;

    DECLARE @Now datetime2(3) = SYSUTCDATETIME();

    DECLARE @ActorId int, @ActorKey varchar(50);
    EXEC internal.usp_Session_RequireAdmin @TokenHash, @Now, @ActorId OUTPUT, @ActorKey OUTPUT;

    IF @ActorId IS NULL
    BEGIN
        SELECT CAST(1 AS tinyint) AS Status;
        RETURN;
    END;

    -- Allowed on the caller's own account. A NULL id names no account.
    DECLARE @TargetKey varchar(50), @TargetThrottleKey binary(32);
    SELECT @TargetKey = u.UsernameKey,
           @TargetThrottleKey = CAST(HASHBYTES('SHA2_256', a.EnumerationSecret + CAST(u.UsernameKey AS varbinary(50))) AS binary(32))
    FROM dbo.Users AS u
    JOIN dbo.AuthSettings AS a ON a.SettingsId = 1
    WHERE u.UserId = @TargetId;

    IF @TargetKey IS NULL
    BEGIN
        SELECT CAST(2 AS tinyint) AS Status;
        RETURN;
    END;

    BEGIN TRY
        BEGIN TRANSACTION;

        -- Clears the counter, the pause and the pause level of the account's name.
        DELETE FROM dbo.LoginThrottle WHERE ThrottleKey = @TargetThrottleKey;

        -- Logged only if there was something to clear.
        IF @@ROWCOUNT > 0
            INSERT INTO dbo.AuthAudit (OccurredAt, EventType, UsernameKey, UserId, ActorUserId)
            VALUES (@Now, 'UserUnlocked', @TargetKey, @TargetId, @ActorId);

        COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH;

    SELECT CAST(0 AS tinyint) AS Status;
END;
GO

/* ------------------------------------------------------------------------------------------
   app: preferences (any role, own account only: there is no user parameter)
------------------------------------------------------------------------------------------ */

CREATE PROCEDURE app.usp_Preferences_Get
    @SessionToken binary(32)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    -- Parameters -> locals. No statement below uses a parameter.
    DECLARE @TokenHash binary(32) = CAST(HASHBYTES('SHA2_256', @SessionToken) AS binary(32));

    DECLARE @Now datetime2(3) = SYSUTCDATETIME();

    -- One row for a valid session (both NULL when nothing is stored), zero rows otherwise.
    SELECT p.Language, p.Theme
    FROM internal.tvf_ValidSession(@TokenHash, @Now) AS v
    LEFT JOIN dbo.UserPreferences AS p ON p.UserId = v.UserId;
END;
GO

CREATE PROCEDURE app.usp_Preferences_Set
    @SessionToken binary(32),
    @Language     varchar(5),
    @Theme        varchar(10)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    -- Parameters -> locals. No statement below uses a parameter.
    DECLARE @TokenHash binary(32) = CAST(HASHBYTES('SHA2_256', @SessionToken) AS binary(32));
    DECLARE @NewLanguage varchar(5) = @Language;
    DECLARE @NewTheme varchar(10) = @Theme;

    DECLARE @Now datetime2(3) = SYSUTCDATETIME();

    DECLARE @UserId int, @SessionId bigint;
    SELECT @UserId = UserId, @SessionId = SessionId
    FROM internal.tvf_ValidSession(@TokenHash, @Now);

    IF @UserId IS NULL
    BEGIN
        -- No valid session: nothing is written.
        SELECT CAST(1 AS tinyint) AS Status;
        RETURN;
    END;

    -- Exact values only: binary comparison, and DATALENGTH = LEN rejects trailing spaces.
    IF @NewLanguage IS NULL
       OR @NewLanguage COLLATE Latin1_General_100_BIN2 NOT IN ('en', 'ro')
       OR DATALENGTH(@NewLanguage) <> LEN(@NewLanguage)
       OR @NewTheme IS NULL
       OR @NewTheme COLLATE Latin1_General_100_BIN2 NOT IN ('Light', 'Dark')
       OR DATALENGTH(@NewTheme) <> LEN(@NewTheme)
    BEGIN
        SELECT CAST(2 AS tinyint) AS Status;
        RETURN;
    END;

    BEGIN TRY
        BEGIN TRANSACTION;

        -- Upsert without a race: the key (or the key range, when there is no row yet) stays
        -- locked until the insert.
        UPDATE dbo.UserPreferences WITH (UPDLOCK, HOLDLOCK)
        SET Language = @NewLanguage, Theme = @NewTheme, UpdatedAt = @Now
        WHERE UserId = @UserId;

        IF @@ROWCOUNT = 0
            INSERT INTO dbo.UserPreferences (UserId, Language, Theme, UpdatedAt)
            VALUES (@UserId, @NewLanguage, @NewTheme, @Now);

        UPDATE dbo.Sessions SET LastSeenAt = @Now WHERE SessionId = @SessionId;

        COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH;

    SELECT CAST(0 AS tinyint) AS Status;
END;
GO

-- No new grants: GRANT EXECUTE ON SCHEMA::app TO licenta_app (001) covers the procedures above.

INSERT INTO dbo.SchemaVersion (Version, Description)
VALUES (2, N'User administration and per-user preferences');
GO
