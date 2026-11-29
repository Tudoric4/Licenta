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

    - No app.* procedure runs inside a caller's transaction. A member of licenta_app could
      otherwise open a transaction, call a procedure and keep the locks it took (for example the
      key-range lock usp_Auth_Begin takes on dbo.LoginThrottle) for as long as it likes, which
      blocks every login. Each app.* procedure therefore starts with SET IMPLICIT_TRANSACTIONS OFF
      (so that its own statements cannot open one silently) and refuses to run when
      @@TRANCOUNT > 0. This migration also re-creates the procedures of 001 with that guard; their
      bodies are otherwise unchanged, except usp_Session_Get and usp_Users_Create (see there).

    Lock order (extends the rule of 001: a throttle row is always locked first):
    LoginThrottle row of the target account, then the dbo.Users rows of the caller and the
    target in ascending UserId order (update locks only), then dbo.Sessions, and only at the end
    the change to dbo.Users. Login and own-password change lock the throttle row first as well.
    The Users rows are changed last on purpose: usp_Session_Get and usp_Auth_Logout hold a lock
    on a Sessions row while they read the Users row, so a procedure that held an exclusive lock
    on the Users row while waiting for the Sessions row would deadlock with them. For the same
    reason IX_Sessions_UserId no longer includes RevokedAt (see below).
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

-- The index used to INCLUDE RevokedAt, so every logout also wrote to it, after locking the row
-- in the clustered index. Revoking all sessions of a user locks the same two indexes in the
-- opposite order (index first, row second): a deadlock. Without the included column a logout
-- touches only the clustered index.
DROP INDEX IX_Sessions_UserId ON dbo.Sessions;
GO
CREATE INDEX IX_Sessions_UserId ON dbo.Sessions (UserId);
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

    -- Never inside a caller's transaction (see the header).
    SET IMPLICIT_TRANSACTIONS OFF;
    IF @@TRANCOUNT > 0
        THROW 50002, N'This procedure cannot be called inside a transaction.', 1;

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

    -- Never inside a caller's transaction (see the header).
    SET IMPLICIT_TRANSACTIONS OFF;
    IF @@TRANCOUNT > 0
        THROW 50002, N'This procedure cannot be called inside a transaction.', 1;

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
            -- Disabling ends the sessions for good: a later re-enable does not revive them.
            -- Sessions first, Users last (lock order, see the header).
            IF @NewActive = 0
                UPDATE dbo.Sessions SET RevokedAt = @Now WHERE UserId = @TargetId AND RevokedAt IS NULL;

            UPDATE dbo.Users SET IsActive = @NewActive WHERE UserId = @TargetId;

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

    -- Never inside a caller's transaction (see the header).
    SET IMPLICIT_TRANSACTIONS OFF;
    IF @@TRANCOUNT > 0
        THROW 50002, N'This procedure cannot be called inside a transaction.', 1;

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
            -- Every session of the target ends; the counter and pause of its name are cleared.
            -- Sessions first, Users last (lock order, see the header).
            UPDATE dbo.Sessions SET RevokedAt = @Now WHERE UserId = @TargetId AND RevokedAt IS NULL;

            DELETE FROM dbo.LoginThrottle WHERE ThrottleKey = @TargetThrottleKey;

            -- Works for a disabled account too; it stays disabled.
            UPDATE dbo.Users
            SET PasswordSalt = @NewSalt, PasswordVerifier = @ProofHash, PasswordChangedAt = @Now
            WHERE UserId = @TargetId;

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

    -- Never inside a caller's transaction (see the header).
    SET IMPLICIT_TRANSACTIONS OFF;
    IF @@TRANCOUNT > 0
        THROW 50002, N'This procedure cannot be called inside a transaction.', 1;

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

    -- Not on the caller's own account. The attempt limit is what makes a stolen session token
    -- insufficient: usp_Users_SetOwnPassword asks for the current password and counts every
    -- check. If the holder of an Admin token could clear the counter of that same account, it
    -- could verify password guesses without any limit.
    IF @TargetId = @ActorId
    BEGIN
        SELECT CAST(3 AS tinyint) AS Status;
        RETURN;
    END;

    -- A NULL id names no account.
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

    DECLARE @Status tinyint, @Locked bit, @StillAdmin bit = 0;

    BEGIN TRY
        BEGIN TRANSACTION;

        -- Lock order (header): target's throttle key, then the caller's Users row.
        SELECT @Locked = 1 FROM dbo.LoginThrottle WITH (UPDLOCK, HOLDLOCK) WHERE ThrottleKey = @TargetThrottleKey;
        SELECT @Locked = 1 FROM dbo.Users WITH (UPDLOCK, HOLDLOCK) WHERE UserId = @ActorId;

        -- Re-check under the lock that the caller is still an active Admin with a valid session.
        SELECT @StillAdmin = 1
        FROM internal.tvf_ValidSession(@TokenHash, @Now)
        WHERE UserId = @ActorId AND Role = 'Admin';

        IF @StillAdmin = 0
            SET @Status = 1;
        ELSE
        BEGIN
            -- Clears the counter, the pause and the pause level of the account's name.
            DELETE FROM dbo.LoginThrottle WHERE ThrottleKey = @TargetThrottleKey;

            -- Logged only if there was something to clear.
            IF @@ROWCOUNT > 0
                INSERT INTO dbo.AuthAudit (OccurredAt, EventType, UsernameKey, UserId, ActorUserId)
                VALUES (@Now, 'UserUnlocked', @TargetKey, @TargetId, @ActorId);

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

/* ------------------------------------------------------------------------------------------
   app: preferences (any role, own account only: there is no user parameter)
------------------------------------------------------------------------------------------ */

CREATE PROCEDURE app.usp_Preferences_Get
    @SessionToken binary(32)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    -- Never inside a caller's transaction (see the header).
    SET IMPLICIT_TRANSACTIONS OFF;
    IF @@TRANCOUNT > 0
        THROW 50002, N'This procedure cannot be called inside a transaction.', 1;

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

    -- Never inside a caller's transaction (see the header).
    SET IMPLICIT_TRANSACTIONS OFF;
    IF @@TRANCOUNT > 0
        THROW 50002, N'This procedure cannot be called inside a transaction.', 1;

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

/* ------------------------------------------------------------------------------------------
   app: the procedures of migration 001, re-created so that none of them runs inside a caller's
   transaction (see the header). Each body is the one from 001_auth.sql with the guard added after
   SET XACT_ABORT ON, and nothing else changed, with two exceptions, each marked in its body:
   app.usp_Session_Get (no lock conversion on the session row any more) and app.usp_Users_Create
   (re-checks the caller under a lock, like the other administration procedures).
------------------------------------------------------------------------------------------ */

ALTER PROCEDURE app.usp_App_GetState
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    -- Never inside a caller's transaction (see the header).
    SET IMPLICIT_TRANSACTIONS OFF;
    IF @@TRANCOUNT > 0
        THROW 50002, N'This procedure cannot be called inside a transaction.', 1;

    SELECT CAST(ISNULL((SELECT MAX(Version) FROM dbo.SchemaVersion), 0) AS int)            AS SchemaVersion,
           CAST(CASE WHEN EXISTS (SELECT 1 FROM dbo.Users) THEN 1 ELSE 0 END AS bit)      AS HasUsers,
           a.BcryptWorkFactor                                                             AS BcryptWorkFactor
    FROM dbo.AuthSettings AS a
    WHERE a.SettingsId = 1;
END;
GO

ALTER PROCEDURE app.usp_Auth_Begin
    @Username nvarchar(100)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    -- Never inside a caller's transaction (see the header).
    SET IMPLICIT_TRANSACTIONS OFF;
    IF @@TRANCOUNT > 0
        THROW 50002, N'This procedure cannot be called inside a transaction.', 1;

    -- Parameters -> locals. No statement below uses a parameter.
    DECLARE @TypedName nvarchar(100) = @Username;

    DECLARE @Now datetime2(3) = SYSUTCDATETIME();
    DECLARE @Normalized nvarchar(50) = internal.ufn_NormalizeUsername(@TypedName);

    IF @Normalized IS NULL
    BEGIN
        -- Invalid input: the counter is not touched.
        SELECT CAST(2 AS tinyint) AS Status, CAST(NULL AS uniqueidentifier) AS AttemptId,
               CAST(NULL AS varchar(29)) AS Salt, CAST(NULL AS int) AS RetryAfterSeconds;
        RETURN;
    END;

    DECLARE @Key varchar(50) = internal.ufn_UsernameKey(@Normalized);

    DECLARE @Secret binary(32), @Factor tinyint, @Window int, @Retention int;
    SELECT @Secret = EnumerationSecret, @Factor = BcryptWorkFactor,
           @Window = FailureWindowSeconds, @Retention = AuditRetentionDays
    FROM dbo.AuthSettings WHERE SettingsId = 1;

    DECLARE @ThrottleKey binary(32) = CAST(HASHBYTES('SHA2_256', @Secret + CAST(@Key AS varbinary(50))) AS binary(32));

    -- Opportunistic cleanup, bounded and best effort. Each DELETE is its own short statement
    -- (no surrounding transaction) and skips locked rows, so it never holds locks that the
    -- login transaction below waits for.
    BEGIN TRY
        DECLARE @ThrottleCutoff datetime2(3) = DATEADD(second, -@Window, @Now);

        DELETE TOP (200) FROM dbo.AuthAttempts WITH (READPAST)
        WHERE CreatedAt < DATEADD(minute, -10, @Now);

        DELETE TOP (200) FROM dbo.LoginThrottle WITH (READPAST)
        WHERE LastAttemptAt <= @ThrottleCutoff
          AND (LockoutEnd IS NULL OR LockoutEnd <= @ThrottleCutoff)
          AND ThrottleKey <> @ThrottleKey;

        DELETE TOP (200) FROM dbo.Sessions WITH (READPAST)
        WHERE ExpiresAt < DATEADD(day, -7, @Now);

        DELETE TOP (200) FROM dbo.AuthAudit WITH (READPAST)
        WHERE OccurredAt < DATEADD(day, -@Retention, @Now);
    END TRY
    BEGIN CATCH
        -- Only a deadlock or lock timeout of the cleanup itself is ignored.
        IF ERROR_NUMBER() NOT IN (1205, 1222) THROW;
    END CATCH;

    -- Real salt, or a stable fake one for an unknown name (see internal.ufn_FakeSaltFromHash).
    DECLARE @UserId int, @Salt varchar(29);
    SELECT @UserId = UserId, @Salt = PasswordSalt FROM dbo.Users WHERE UsernameKey = @Key;
    IF @UserId IS NULL
    BEGIN
        DECLARE @FakeHash binary(32) =
            CAST(HASHBYTES('SHA2_256', @Secret + CAST('fake-salt:' AS varbinary(10)) + CAST(@Key AS varbinary(50))) AS binary(32));
        SET @Salt = internal.ufn_FakeSaltFromHash(@FakeHash, @Factor);
    END;

    DECLARE @Granted bit, @RetryAfter int, @AttemptId uniqueidentifier = NULL;

    BEGIN TRY
        BEGIN TRANSACTION;

        EXEC internal.usp_Throttle_Acquire @ThrottleKey, @Now, @UserId, @Granted OUTPUT, @RetryAfter OUTPUT;

        IF @Granted = 1
        BEGIN
            SET @AttemptId = NEWID();
            INSERT INTO dbo.AuthAttempts (AttemptId, ThrottleKey, UserId, CreatedAt, ConsumedAt)
            VALUES (@AttemptId, @ThrottleKey, @UserId, @Now, NULL);
        END;

        COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH;

    IF @Granted = 1
        SELECT CAST(0 AS tinyint) AS Status, @AttemptId AS AttemptId,
               @Salt AS Salt, CAST(NULL AS int) AS RetryAfterSeconds;
    ELSE
        SELECT CAST(1 AS tinyint) AS Status, CAST(NULL AS uniqueidentifier) AS AttemptId,
               CAST(NULL AS varchar(29)) AS Salt, @RetryAfter AS RetryAfterSeconds;
END;
GO

ALTER PROCEDURE app.usp_Auth_Complete
    @AttemptId uniqueidentifier,
    @Proof     varchar(100),
    @Machine   nvarchar(64) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    -- Never inside a caller's transaction (see the header).
    SET IMPLICIT_TRANSACTIONS OFF;
    IF @@TRANCOUNT > 0
        THROW 50002, N'This procedure cannot be called inside a transaction.', 1;

    -- Parameters -> locals. No statement below uses a parameter.
    DECLARE @Attempt uniqueidentifier = @AttemptId;
    DECLARE @ProofHash binary(32) = CAST(HASHBYTES('SHA2_256', @Proof) AS binary(32));
    DECLARE @ClientMachine nvarchar(64) = @Machine;

    DECLARE @Now datetime2(3) = SYSUTCDATETIME();
    DECLARE @Lifetime int, @Factor tinyint, @AbsoluteHours int;
    SELECT @Lifetime = AttemptLifetimeSeconds, @Factor = BcryptWorkFactor, @AbsoluteHours = SessionAbsoluteHours
    FROM dbo.AuthSettings WHERE SettingsId = 1;

    DECLARE @ThrottleKey binary(32), @AttemptUserId int;
    SELECT @ThrottleKey = ThrottleKey, @AttemptUserId = UserId FROM dbo.AuthAttempts WHERE AttemptId = @Attempt;

    DECLARE @Consumed int = 0, @UserId int, @Username nvarchar(50), @Role varchar(20), @Salt varchar(29),
            @Token binary(32), @RetryAfter int, @Locked bit;

    -- Unknown attempt: no transaction, no audit row (nothing ties it to an account).
    IF @ThrottleKey IS NOT NULL
    BEGIN
    BEGIN TRY
        BEGIN TRANSACTION;

        -- Same lock order as usp_Auth_Begin: throttle key first.
        SELECT @Locked = 1 FROM dbo.LoginThrottle WITH (UPDLOCK, HOLDLOCK) WHERE ThrottleKey = @ThrottleKey;

        -- Single use: one atomic UPDATE claims the attempt; a second caller finds ConsumedAt set.
        UPDATE dbo.AuthAttempts
        SET ConsumedAt = @Now
        WHERE AttemptId = @Attempt
          AND ConsumedAt IS NULL
          AND CreatedAt > DATEADD(second, -@Lifetime, @Now);
        SET @Consumed = @@ROWCOUNT;

        -- The user is the one recorded at Begin. The verifier is compared inside the query;
        -- it never leaves the database.
        IF @Consumed = 1 AND @AttemptUserId IS NOT NULL
            SELECT @UserId = UserId, @Username = Username, @Role = Role, @Salt = PasswordSalt
            FROM dbo.Users
            WHERE UserId = @AttemptUserId
              AND IsActive = 1
              AND PasswordVerifier = @ProofHash;

        IF @UserId IS NOT NULL
        BEGIN
            -- 32 random bytes; only SHA2_256(token) is stored, the token is returned once.
            SET @Token = CAST(CRYPT_GEN_RANDOM(32) AS binary(32));
            DECLARE @TokenHash binary(32) = CAST(HASHBYTES('SHA2_256', @Token) AS binary(32));

            INSERT INTO dbo.Sessions (TokenHash, UserId, CreatedAt, LastSeenAt, ExpiresAt, RevokedAt, Machine)
            VALUES (@TokenHash, @UserId, @Now, @Now, DATEADD(hour, @AbsoluteHours, @Now), NULL, @ClientMachine);

            UPDATE dbo.Users SET LastLoginAt = @Now WHERE UserId = @UserId;

            -- A successful login clears the counter and the level.
            DELETE FROM dbo.LoginThrottle WHERE ThrottleKey = @ThrottleKey;

            INSERT INTO dbo.AuthAudit (OccurredAt, EventType, UsernameKey, UserId, Machine)
            SELECT @Now, 'LoginSucceeded', u.UsernameKey, u.UserId, @ClientMachine
            FROM dbo.Users AS u WHERE u.UserId = @UserId;
        END
        ELSE IF @Consumed = 1
        BEGIN
            -- The attempt was counted in usp_Auth_Begin; here we only start the pause if this
            -- was the last allowed verification.
            EXEC internal.usp_Throttle_RecordFailure @ThrottleKey, @Now, @AttemptUserId, @RetryAfter OUTPUT;

            -- Logged only for an existing account; expired or reused attempts are not logged.
            INSERT INTO dbo.AuthAudit (OccurredAt, EventType, UsernameKey, UserId, Machine)
            SELECT @Now, 'LoginFailed', u.UsernameKey, u.UserId, @ClientMachine
            FROM dbo.Users AS u WHERE u.UserId = @AttemptUserId;
        END;

        COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH;
    END;

    IF @UserId IS NOT NULL
        SELECT CAST(0 AS tinyint) AS Status, @Token AS SessionToken, @UserId AS UserId,
               @Username AS Username, @Role AS Role,
               CAST(CASE WHEN ISNULL(internal.ufn_SaltCost(@Salt), 0) <> @Factor THEN 1 ELSE 0 END AS bit) AS NeedsRehash,
               CAST(NULL AS int) AS RetryAfterSeconds;
    ELSE
        SELECT CAST(1 AS tinyint) AS Status, CAST(NULL AS binary(32)) AS SessionToken, CAST(NULL AS int) AS UserId,
               CAST(NULL AS nvarchar(50)) AS Username, CAST(NULL AS varchar(20)) AS Role,
               CAST(NULL AS bit) AS NeedsRehash, @RetryAfter AS RetryAfterSeconds;
END;
GO

ALTER PROCEDURE app.usp_Auth_Logout
    @SessionToken binary(32)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    -- Never inside a caller's transaction (see the header).
    SET IMPLICIT_TRANSACTIONS OFF;
    IF @@TRANCOUNT > 0
        THROW 50002, N'This procedure cannot be called inside a transaction.', 1;

    -- Parameters -> locals. No statement below uses a parameter.
    DECLARE @TokenHash binary(32) = CAST(HASHBYTES('SHA2_256', @SessionToken) AS binary(32));

    DECLARE @Now datetime2(3) = SYSUTCDATETIME();
    DECLARE @Revoked TABLE (UserId int NOT NULL, Machine nvarchar(64) NULL);

    BEGIN TRY
        BEGIN TRANSACTION;

        UPDATE dbo.Sessions
        SET RevokedAt = @Now
        OUTPUT inserted.UserId, inserted.Machine INTO @Revoked (UserId, Machine)
        WHERE TokenHash = @TokenHash
          AND RevokedAt IS NULL;

        INSERT INTO dbo.AuthAudit (OccurredAt, EventType, UsernameKey, UserId, Machine)
        SELECT @Now, 'Logout', u.UsernameKey, r.UserId, r.Machine
        FROM @Revoked AS r
        JOIN dbo.Users AS u ON u.UserId = r.UserId;

        COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH;
END;
GO

ALTER PROCEDURE app.usp_Session_Get
    @SessionToken binary(32)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    -- Never inside a caller's transaction (see the header).
    SET IMPLICIT_TRANSACTIONS OFF;
    IF @@TRANCOUNT > 0
        THROW 50002, N'This procedure cannot be called inside a transaction.', 1;

    -- Parameters -> locals. No statement below uses a parameter.
    DECLARE @TokenHash binary(32) = CAST(HASHBYTES('SHA2_256', @SessionToken) AS binary(32));

    DECLARE @Now datetime2(3) = SYSUTCDATETIME();

    -- Changed in 002. The single UPDATE ... FROM of 001 read the session row with a shared lock
    -- and then needed an exclusive lock on the same row: two calls for one session, or a call
    -- and a logout, deadlocked on that conversion. Now the row is read first (the shared lock
    -- ends with the statement) and then updated by its key.
    DECLARE @SessionId bigint, @UserId int, @Username nvarchar(50), @Role varchar(20), @Salt varchar(29);
    SELECT @SessionId = SessionId, @UserId = UserId, @Username = Username, @Role = Role, @Salt = PasswordSalt
    FROM internal.tvf_ValidSession(@TokenHash, @Now);

    IF @SessionId IS NULL
    BEGIN
        -- Zero rows, with the columns of the contract.
        SELECT @UserId AS UserId, @Username AS Username, @Role AS Role, @Salt AS PasswordSalt WHERE 1 = 0;
        RETURN;
    END;

    -- Revoked in the meantime (logout, account disabled, password reset): not valid any more.
    UPDATE dbo.Sessions SET LastSeenAt = @Now WHERE SessionId = @SessionId AND RevokedAt IS NULL;

    SELECT @UserId AS UserId, @Username AS Username, @Role AS Role, @Salt AS PasswordSalt
    WHERE @@ROWCOUNT = 1;
END;
GO

ALTER PROCEDURE app.usp_Users_CreateFirstAdmin
    @Username nvarchar(100),
    @Salt     varchar(29),
    @Proof    varchar(100),
    @Machine  nvarchar(64) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    -- Never inside a caller's transaction (see the header).
    SET IMPLICIT_TRANSACTIONS OFF;
    IF @@TRANCOUNT > 0
        THROW 50002, N'This procedure cannot be called inside a transaction.', 1;

    -- Parameters -> locals. No statement below uses a parameter.
    DECLARE @NameIn nvarchar(100) = @Username;
    DECLARE @NewSalt varchar(29) = @Salt;
    DECLARE @ClientMachine nvarchar(64) = @Machine;
    DECLARE @ProofHash binary(32) = CAST(HASHBYTES('SHA2_256', @Proof) AS binary(32));
    -- Proof format: 60 characters, starts with the salt, then 31 BCrypt base64 characters.
    DECLARE @ProofFormatOk bit = CASE
        WHEN DATALENGTH(@Proof) = 60 AND DATALENGTH(@Salt) = 29
         AND CAST(LEFT(@Proof, 29) AS varbinary(29)) = CAST(@Salt AS varbinary(29))
         AND SUBSTRING(@Proof, 30, 31) COLLATE Latin1_General_100_BIN2 LIKE REPLICATE(CAST('[./A-Za-z0-9]' AS varchar(max)), 31)
        THEN 1 ELSE 0 END;

    DECLARE @Now datetime2(3) = SYSUTCDATETIME();

    -- Already initialized: answer at once, without locking the table and without an audit row.
    IF EXISTS (SELECT 1 FROM dbo.Users)
    BEGIN
        SELECT CAST(1 AS tinyint) AS Status, CAST(NULL AS int) AS UserId;
        RETURN;
    END;

    DECLARE @Factor tinyint;
    SELECT @Factor = BcryptWorkFactor FROM dbo.AuthSettings WHERE SettingsId = 1;

    DECLARE @Normalized nvarchar(50) = internal.ufn_NormalizeUsername(@NameIn);
    DECLARE @Key varchar(50) = internal.ufn_UsernameKey(@Normalized);

    IF @Normalized IS NULL OR internal.ufn_IsValidSalt(@NewSalt, @Factor) = 0 OR @ProofFormatOk = 0
    BEGIN
        SELECT CAST(2 AS tinyint) AS Status, CAST(NULL AS int) AS UserId;
        RETURN;
    END;

    DECLARE @Status tinyint, @UserId int = NULL;

    BEGIN TRY
        BEGIN TRANSACTION;

        -- The table looked empty: re-check under an exclusive table lock held to the end of
        -- the transaction, so two simultaneous calls cannot both insert.
        IF EXISTS (SELECT 1 FROM dbo.Users WITH (TABLOCKX, HOLDLOCK))
            SET @Status = 1;
        ELSE
        BEGIN
            INSERT INTO dbo.Users (Username, UsernameKey, PasswordSalt, PasswordVerifier, Role, IsActive,
                                   CreatedAt, CreatedByUserId, PasswordChangedAt, LastLoginAt)
            VALUES (@Normalized, @Key, @NewSalt, @ProofHash, 'Admin', 1, @Now, NULL, @Now, NULL);
            SET @UserId = CAST(SCOPE_IDENTITY() AS int);
            SET @Status = 0;

            INSERT INTO dbo.AuthAudit (OccurredAt, EventType, UsernameKey, UserId, Machine)
            VALUES (@Now, 'FirstAdminCreated', @Key, @UserId, @ClientMachine);
        END;

        COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH;

    SELECT @Status AS Status, @UserId AS UserId;
END;
GO

ALTER PROCEDURE app.usp_Users_Create
    @SessionToken binary(32),
    @Username     nvarchar(100),
    @Role         varchar(20),
    @Salt         varchar(29),
    @Proof        varchar(100)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    -- Never inside a caller's transaction (see the header).
    SET IMPLICIT_TRANSACTIONS OFF;
    IF @@TRANCOUNT > 0
        THROW 50002, N'This procedure cannot be called inside a transaction.', 1;

    -- Parameters -> locals. No statement below uses a parameter.
    DECLARE @TokenHash binary(32) = CAST(HASHBYTES('SHA2_256', @SessionToken) AS binary(32));
    DECLARE @NameIn nvarchar(100) = @Username;
    DECLARE @NewRole varchar(20) = @Role;
    DECLARE @NewSalt varchar(29) = @Salt;
    DECLARE @ProofHash binary(32) = CAST(HASHBYTES('SHA2_256', @Proof) AS binary(32));
    DECLARE @ProofFormatOk bit = CASE
        WHEN DATALENGTH(@Proof) = 60 AND DATALENGTH(@Salt) = 29
         AND CAST(LEFT(@Proof, 29) AS varbinary(29)) = CAST(@Salt AS varbinary(29))
         AND SUBSTRING(@Proof, 30, 31) COLLATE Latin1_General_100_BIN2 LIKE REPLICATE(CAST('[./A-Za-z0-9]' AS varchar(max)), 31)
        THEN 1 ELSE 0 END;

    DECLARE @Now datetime2(3) = SYSUTCDATETIME();

    -- The role is read from the session, never taken from the client.
    DECLARE @ActorId int, @ActorKey varchar(50), @ActorRole varchar(20), @SessionId bigint;
    SELECT @ActorId = UserId, @ActorKey = UsernameKey, @ActorRole = Role, @SessionId = SessionId
    FROM internal.tvf_ValidSession(@TokenHash, @Now);

    IF @ActorId IS NULL
    BEGIN
        -- No valid session: nothing ties the call to an account, so nothing is logged.
        SELECT CAST(1 AS tinyint) AS Status, CAST(NULL AS int) AS UserId;
        RETURN;
    END;

    IF @ActorRole COLLATE Latin1_General_100_BIN2 <> 'Admin'
    BEGIN
        -- Valid session, wrong role: at most one audit row per actor per minute. The check
        -- and the insert are serialized per actor by the range lock on IX_AuthAudit_Actor_Event.
        BEGIN TRY
            BEGIN TRANSACTION;
            IF NOT EXISTS (SELECT 1 FROM dbo.AuthAudit WITH (UPDLOCK, HOLDLOCK)
                           WHERE ActorUserId = @ActorId
                             AND EventType = 'UnauthorizedCall'
                             AND OccurredAt > DATEADD(minute, -1, @Now))
                INSERT INTO dbo.AuthAudit (OccurredAt, EventType, UsernameKey, ActorUserId)
                VALUES (@Now, 'UnauthorizedCall', @ActorKey, @ActorId);
            COMMIT TRANSACTION;
        END TRY
        BEGIN CATCH
            IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
            THROW;
        END CATCH;

        SELECT CAST(1 AS tinyint) AS Status, CAST(NULL AS int) AS UserId;
        RETURN;
    END;

    UPDATE dbo.Sessions SET LastSeenAt = @Now WHERE SessionId = @SessionId;

    DECLARE @Factor tinyint;
    SELECT @Factor = BcryptWorkFactor FROM dbo.AuthSettings WHERE SettingsId = 1;

    DECLARE @Normalized nvarchar(50) = internal.ufn_NormalizeUsername(@NameIn);
    DECLARE @Key varchar(50) = internal.ufn_UsernameKey(@Normalized);

    IF @Normalized IS NULL
       OR @NewRole IS NULL
       OR @NewRole COLLATE Latin1_General_100_BIN2 NOT IN ('Admin', 'Operator')
       OR DATALENGTH(@NewRole) <> LEN(@NewRole)   -- 'Admin ' would otherwise compare equal to 'Admin'
       OR internal.ufn_IsValidSalt(@NewSalt, @Factor) = 0
       OR @ProofFormatOk = 0
    BEGIN
        SELECT CAST(3 AS tinyint) AS Status, CAST(NULL AS int) AS UserId;
        RETURN;
    END;

    DECLARE @Status tinyint, @UserId int = NULL, @Locked bit, @StillAdmin bit = 0;

    BEGIN TRY
        BEGIN TRANSACTION;

        -- New in 002: re-check under a lock on the caller's row that the caller is still an
        -- active Admin with a valid session. An Admin disabled a moment ago creates nothing.
        SELECT @Locked = 1 FROM dbo.Users WITH (UPDLOCK, HOLDLOCK) WHERE UserId = @ActorId;

        SELECT @StillAdmin = 1
        FROM internal.tvf_ValidSession(@TokenHash, @Now)
        WHERE UserId = @ActorId AND Role = 'Admin';

        IF @StillAdmin = 0
            SET @Status = 1;
        ELSE IF EXISTS (SELECT 1 FROM dbo.Users WITH (UPDLOCK, HOLDLOCK) WHERE UsernameKey = @Key)
            SET @Status = 2;
        ELSE
        BEGIN
            INSERT INTO dbo.Users (Username, UsernameKey, PasswordSalt, PasswordVerifier, Role, IsActive,
                                   CreatedAt, CreatedByUserId, PasswordChangedAt, LastLoginAt)
            VALUES (@Normalized, @Key, @NewSalt, @ProofHash, @NewRole, 1, @Now, @ActorId, @Now, NULL);
            SET @UserId = CAST(SCOPE_IDENTITY() AS int);
            SET @Status = 0;

            INSERT INTO dbo.AuthAudit (OccurredAt, EventType, UsernameKey, UserId, ActorUserId)
            VALUES (@Now, 'UserCreated', @Key, @UserId, @ActorId);
        END;

        COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH;

    SELECT @Status AS Status, @UserId AS UserId;
END;
GO

ALTER PROCEDURE app.usp_Users_SetOwnPassword
    @SessionToken binary(32),
    @CurrentProof varchar(100),
    @NewSalt      varchar(29),
    @NewProof     varchar(100)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    -- Never inside a caller's transaction (see the header).
    SET IMPLICIT_TRANSACTIONS OFF;
    IF @@TRANCOUNT > 0
        THROW 50002, N'This procedure cannot be called inside a transaction.', 1;

    -- Parameters -> locals. No statement below uses a parameter.
    DECLARE @TokenHash binary(32) = CAST(HASHBYTES('SHA2_256', @SessionToken) AS binary(32));
    DECLARE @CurrentHash binary(32) = CAST(HASHBYTES('SHA2_256', @CurrentProof) AS binary(32));
    DECLARE @CurrentSaltPart varchar(29) = LEFT(@CurrentProof, 29);   -- the salt prefix is not secret
    DECLARE @CurrentFormatOk bit = CASE
        WHEN DATALENGTH(@CurrentProof) = 60
         AND SUBSTRING(@CurrentProof, 30, 31) COLLATE Latin1_General_100_BIN2 LIKE REPLICATE(CAST('[./A-Za-z0-9]' AS varchar(max)), 31)
        THEN 1 ELSE 0 END;
    DECLARE @Salt varchar(29) = @NewSalt;
    DECLARE @NewHash binary(32) = CAST(HASHBYTES('SHA2_256', @NewProof) AS binary(32));
    DECLARE @NewFormatOk bit = CASE
        WHEN DATALENGTH(@NewProof) = 60 AND DATALENGTH(@NewSalt) = 29
         AND CAST(LEFT(@NewProof, 29) AS varbinary(29)) = CAST(@NewSalt AS varbinary(29))
         AND SUBSTRING(@NewProof, 30, 31) COLLATE Latin1_General_100_BIN2 LIKE REPLICATE(CAST('[./A-Za-z0-9]' AS varchar(max)), 31)
        THEN 1 ELSE 0 END;

    DECLARE @Now datetime2(3) = SYSUTCDATETIME();

    DECLARE @UserId int, @Key varchar(50), @SessionId bigint;
    SELECT @UserId = UserId, @Key = UsernameKey, @SessionId = SessionId
    FROM internal.tvf_ValidSession(@TokenHash, @Now);

    IF @UserId IS NULL
    BEGIN
        -- No valid session: nothing is logged.
        SELECT CAST(1 AS tinyint) AS Status, CAST(NULL AS int) AS RetryAfterSeconds;
        RETURN;
    END;

    DECLARE @Factor tinyint, @Secret binary(32);
    SELECT @Factor = BcryptWorkFactor, @Secret = EnumerationSecret FROM dbo.AuthSettings WHERE SettingsId = 1;

    IF @CurrentFormatOk = 0
       OR internal.ufn_IsValidSalt(@CurrentSaltPart, NULL) = 0
       OR internal.ufn_IsValidSalt(@Salt, @Factor) = 0
       OR @NewFormatOk = 0
    BEGIN
        SELECT CAST(3 AS tinyint) AS Status, CAST(NULL AS int) AS RetryAfterSeconds;
        RETURN;
    END;

    DECLARE @ThrottleKey binary(32) = CAST(HASHBYTES('SHA2_256', @Secret + CAST(@Key AS varbinary(50))) AS binary(32));
    DECLARE @Status tinyint, @Granted bit, @RetryAfter int, @Match bit = 0;

    BEGIN TRY
        BEGIN TRANSACTION;

        -- A stolen session token is not enough: the current password is required, and each
        -- check counts on the same throttle as a login (counted before verifying).
        EXEC internal.usp_Throttle_Acquire @ThrottleKey, @Now, @UserId, @Granted OUTPUT, @RetryAfter OUTPUT;

        IF @Granted = 0
            SET @Status = 4;   -- paused: not verified, not logged (beyond the pause itself)
        ELSE
        BEGIN
            SELECT @Match = 1
            FROM dbo.Users WITH (UPDLOCK)
            WHERE UserId = @UserId
              AND IsActive = 1
              AND PasswordVerifier = @CurrentHash;

            IF @Match = 1
            BEGIN
                UPDATE dbo.Users
                SET PasswordSalt = @Salt, PasswordVerifier = @NewHash, PasswordChangedAt = @Now
                WHERE UserId = @UserId;

                -- Every other session of this user ends; the caller's session stays.
                UPDATE dbo.Sessions
                SET RevokedAt = @Now
                WHERE UserId = @UserId AND SessionId <> @SessionId AND RevokedAt IS NULL;

                UPDATE dbo.Sessions SET LastSeenAt = @Now WHERE SessionId = @SessionId;

                DELETE FROM dbo.LoginThrottle WHERE ThrottleKey = @ThrottleKey;

                INSERT INTO dbo.AuthAudit (OccurredAt, EventType, UsernameKey, UserId, ActorUserId)
                VALUES (@Now, 'PasswordChanged', @Key, @UserId, @UserId);
                SET @Status = 0;
                SET @RetryAfter = NULL;
            END
            ELSE
            BEGIN
                EXEC internal.usp_Throttle_RecordFailure @ThrottleKey, @Now, @UserId, @RetryAfter OUTPUT;

                INSERT INTO dbo.AuthAudit (OccurredAt, EventType, UsernameKey, UserId, ActorUserId)
                VALUES (@Now, 'LoginFailed', @Key, @UserId, @UserId);
                SET @Status = 2;
            END;
        END;

        COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH;

    SELECT @Status AS Status, @RetryAfter AS RetryAfterSeconds;
END;
GO

-- No new grants: GRANT EXECUTE ON SCHEMA::app TO licenta_app (001) covers the procedures above.

INSERT INTO dbo.SchemaVersion (Version, Description)
VALUES (2, N'User administration and per-user preferences');
GO
