/*
    Migration 012 - staying signed in on a computer ("remembered login").
    Contract: docs/auth.md, section "Login păstrat pe calculator (migrarea 012)". Target:
    SQL Server 2019+ (Express). Requires migration 011.

    Runs in the current database. Batches are separated by GO on its own line; the runner
    (db/setup.ps1, test fixtures) executes all batches on one connection inside one
    transaction, so this file contains no BEGIN TRAN / COMMIT of its own. It applies on top of a
    database at version 11 that already holds data: no existing row is changed.

    Why. The user asked (2026-12-14) that once somebody has signed in on a computer, the
    application opens that account by itself at every start, also after a restart, until the
    user signs out. A session cannot do that: it ends after SessionIdleMinutes without activity
    and after SessionAbsoluteHours in any case, and the application ends it when it closes.

    What it adds.

    1. dbo.RememberedLogins: one row per computer on which an account stays signed in. Only
       SHA2_256 of the token is stored; the token is returned once, to the application, which
       keeps it encrypted for the Windows account (DPAPI) below its data root.
    2. app.usp_Remember_Create: for the account of a valid session, a new remembered login.
    3. app.usp_Remember_Resume: a new session from a remembered login, without a password.
    4. app.usp_Remember_Forget: removes a remembered login (sign-out).
    5. 'SessionResumed' in the list of audit events.

    When a remembered login is valid (internal.tvf_ValidRememberedLogin), decided here:
    - its account is active (a deactivated account cannot come back by itself);
    - the account's password has not changed since the row was made (CreatedAt >=
      Users.PasswordChangedAt): a password reset by an Admin, or a change made by the user on
      another computer, ends every remembered login of the account. The application that made
      the change asks for a new one right after;
    - it was used in the last RememberDays (90) days. Each use moves that window.
    The role is never stored in the row: a resumed session gets the account's current role.
    The first two are also enforced by deletion: the trigger dbo.trg_Users_EndRememberedLogins
    removes every remembered login of an account when it is deactivated or its password changes,
    so an account that is deactivated and later activated again does not come back by itself
    on a computer where it was kept.

    Growth. A row is written only by usp_Remember_Create, for the account of a valid session,
    and each account keeps at most MaxPerAccount (10) rows: the call that adds one removes the
    oldest beyond that, and every row of the account that is no longer valid. Resume writes only
    for a valid row (the row's LastUsedAt, a session, LastLoginAt and one audit row); a token
    that matches nothing writes nothing. Forget deletes. A successful resume also runs the
    bounded cleanup of usp_Auth_Begin (old sessions and audit rows) and removes dead remembered
    logins, so a station that never types a password still cleans up.

    What a remembered login gives away. Whoever can read the token can open the account on any
    computer that reaches the database, until the user signs out (which deletes the row), the
    password changes, the account is deactivated or 90 days pass without a start. The token is
    stored only encrypted for the Windows account that signed in (docs/auth.md).

    Secrets. As everywhere in app.*, the token parameter is turned into its SHA2_256 hash in the
    first DECLARE and never appears in a query or a call (SQL Server keeps parameter values in
    plans). No procedure runs inside a caller's transaction.

    Lock order (extends 002): the LoginThrottle row of the account, then its dbo.Users row
    (update lock), then dbo.Sessions and dbo.RememberedLogins, and only at the end the change to
    dbo.Users (whose trigger deletes RememberedLogins rows) and the audit. Create and Resume take
    the first two locks as usp_Users_SetActive, usp_Users_ResetPassword and the password change
    do, so everything that changes the remembered logins of one account runs one at a time.
    usp_Remember_Forget deletes one row by its token and locks nothing else.
*/

IF OBJECT_ID(N'dbo.SchemaVersion', N'U') IS NULL
    THROW 50000, N'Migration 012 requires migration 011, which has not been applied to this database.', 1;
IF NOT EXISTS (SELECT 1 FROM dbo.SchemaVersion WHERE Version = 11)
    THROW 50000, N'Migration 012 requires migration 011, which has not been applied to this database.', 1;
IF EXISTS (SELECT 1 FROM dbo.SchemaVersion WHERE Version >= 12)
    THROW 50000, N'Migration 012 has already been applied to this database.', 1;
GO

/* ------------------------------------------------------------------------------------------
   Schema changes
------------------------------------------------------------------------------------------ */

ALTER TABLE dbo.AuthAudit DROP CONSTRAINT CK_AuthAudit_EventType;
GO
ALTER TABLE dbo.AuthAudit WITH CHECK ADD CONSTRAINT CK_AuthAudit_EventType CHECK (EventType IN
    ('LoginSucceeded', 'LoginFailed', 'LoginThrottled', 'Logout',
     'FirstAdminCreated', 'UserCreated', 'PasswordChanged', 'UnauthorizedCall',
     'UserDeactivated', 'UserActivated', 'PasswordReset', 'UserUnlocked',
     'SessionResumed'));
GO

CREATE TABLE dbo.RememberedLogins
(
    RememberId bigint        NOT NULL IDENTITY(1, 1) CONSTRAINT PK_RememberedLogins PRIMARY KEY,
    TokenHash  binary(32)    NOT NULL CONSTRAINT UQ_RememberedLogins_TokenHash UNIQUE,   -- SHA2_256(token); the token itself is never stored
    UserId     int           NOT NULL CONSTRAINT FK_RememberedLogins_Users REFERENCES dbo.Users (UserId),
    CreatedAt  datetime2(3)  NOT NULL,
    LastUsedAt datetime2(3)  NOT NULL,
    Machine    nvarchar(64)  NULL       -- from the session that asked for it; sent by the client, not trustworthy
);
GO
CREATE INDEX IX_RememberedLogins_UserId ON dbo.RememberedLogins (UserId, RememberId);
GO

-- A deactivated account, or one whose password changed, keeps no remembered login (header).
-- Runs inside the transaction of the procedure that changed dbo.Users, which already holds the
-- locks of the account (lock order, header).
CREATE TRIGGER dbo.trg_Users_EndRememberedLogins
ON dbo.Users
AFTER UPDATE
AS
BEGIN
    SET NOCOUNT ON;
    IF NOT (UPDATE(IsActive) OR UPDATE(PasswordChangedAt))
        RETURN;

    DELETE r
    FROM dbo.RememberedLogins AS r
    JOIN inserted AS i ON i.UserId = r.UserId
    JOIN deleted AS d ON d.UserId = i.UserId
    WHERE i.IsActive = 0 OR i.PasswordChangedAt <> d.PasswordChangedAt;
END;
GO

/* ------------------------------------------------------------------------------------------
   internal
------------------------------------------------------------------------------------------ */

-- The remembered login for a token hash, if it is valid now (see the header). Inline: expanded
-- into the caller's query, where @TokenHash is the caller's local variable. 90 is RememberDays.
CREATE FUNCTION internal.tvf_ValidRememberedLogin (@TokenHash binary(32), @Now datetime2(3))
RETURNS TABLE
AS
RETURN
    SELECT r.RememberId, u.UserId, u.Username, u.UsernameKey, u.Role
    FROM dbo.RememberedLogins AS r
    JOIN dbo.Users AS u ON u.UserId = r.UserId
    WHERE r.TokenHash = @TokenHash
      AND r.LastUsedAt > DATEADD(day, -90, @Now)
      AND r.CreatedAt >= u.PasswordChangedAt
      AND u.IsActive = 1;
GO

/* ------------------------------------------------------------------------------------------
   app
------------------------------------------------------------------------------------------ */

-- Status 0: RememberToken is the new token (returned only here, only once).
-- Status 1: no valid session; nothing is written.
CREATE PROCEDURE app.usp_Remember_Create
    @SessionToken binary(32)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    -- Never inside a caller's transaction (see 002).
    SET IMPLICIT_TRANSACTIONS OFF;
    IF @@TRANCOUNT > 0
        THROW 50002, N'This procedure cannot be called inside a transaction.', 1;

    -- Parameters -> locals. No statement below uses a parameter.
    DECLARE @TokenHash binary(32) = CAST(HASHBYTES('SHA2_256', @SessionToken) AS binary(32));

    DECLARE @Now datetime2(3) = SYSUTCDATETIME();
    DECLARE @UserId int, @SessionId bigint, @Machine nvarchar(64), @ThrottleKey binary(32);
    SELECT @UserId = v.UserId, @SessionId = v.SessionId, @Machine = s.Machine,
           @ThrottleKey = CAST(HASHBYTES('SHA2_256', a.EnumerationSecret + CAST(v.UsernameKey AS varbinary(50))) AS binary(32))
    FROM internal.tvf_ValidSession(@TokenHash, @Now) AS v
    JOIN dbo.Sessions AS s ON s.SessionId = v.SessionId
    JOIN dbo.AuthSettings AS a ON a.SettingsId = 1;

    IF @UserId IS NULL
    BEGIN
        SELECT CAST(1 AS tinyint) AS Status, CAST(NULL AS binary(32)) AS RememberToken;
        RETURN;
    END;

    -- 32 random bytes; only SHA2_256(token) is stored, the token is returned once.
    DECLARE @Token binary(32) = CAST(CRYPT_GEN_RANDOM(32) AS binary(32));
    DECLARE @NewHash binary(32) = CAST(HASHBYTES('SHA2_256', @Token) AS binary(32));
    DECLARE @PasswordChangedAt datetime2(3), @Locked bit, @Valid bit;

    BEGIN TRY
        BEGIN TRANSACTION;

        -- Lock order (header): the account's throttle key, then its Users row.
        SELECT @Locked = 1 FROM dbo.LoginThrottle WITH (UPDLOCK, HOLDLOCK) WHERE ThrottleKey = @ThrottleKey;
        SELECT @PasswordChangedAt = PasswordChangedAt FROM dbo.Users WITH (UPDLOCK, HOLDLOCK) WHERE UserId = @UserId;

        -- Checked again under the locks: a session ended in between (deactivation, password
        -- reset, logout) gets no remembered login.
        SELECT @Valid = 1 FROM internal.tvf_ValidSession(@TokenHash, @Now) WHERE SessionId = @SessionId;

        IF @Valid = 1
        BEGIN
            UPDATE dbo.Sessions SET LastSeenAt = @Now WHERE SessionId = @SessionId AND RevokedAt IS NULL;

            INSERT INTO dbo.RememberedLogins (TokenHash, UserId, CreatedAt, LastUsedAt, Machine)
            VALUES (@NewHash, @UserId, @Now, @Now, @Machine);

            -- Rows of the account that can never be valid again (90 is RememberDays) ...
            DELETE FROM dbo.RememberedLogins
            WHERE UserId = @UserId
              AND (LastUsedAt <= DATEADD(day, -90, @Now) OR CreatedAt < @PasswordChangedAt);

            -- ... and the oldest beyond MaxPerAccount (10).
            DECLARE @Boundary bigint = (SELECT RememberId
                                        FROM dbo.RememberedLogins
                                        WHERE UserId = @UserId
                                        ORDER BY RememberId DESC
                                        OFFSET 9 ROWS FETCH NEXT 1 ROWS ONLY);
            IF @Boundary IS NOT NULL
                DELETE FROM dbo.RememberedLogins WHERE UserId = @UserId AND RememberId < @Boundary;
        END;

        COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH;

    IF @Valid IS NULL
    BEGIN
        SELECT CAST(1 AS tinyint) AS Status, CAST(NULL AS binary(32)) AS RememberToken;
        RETURN;
    END;

    SELECT CAST(0 AS tinyint) AS Status, @Token AS RememberToken;
END;
GO

-- Status 0: a new session for the account of the remembered login (same columns as
-- usp_Auth_Complete, without NeedsRehash and RetryAfterSeconds).
-- Status 1: the token matches no valid remembered login; nothing is written (apart from the
-- locks, nothing is written either when it stopped being valid during the call).
CREATE PROCEDURE app.usp_Remember_Resume
    @RememberToken binary(32),
    @Machine       nvarchar(64) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    -- Never inside a caller's transaction (see 002).
    SET IMPLICIT_TRANSACTIONS OFF;
    IF @@TRANCOUNT > 0
        THROW 50002, N'This procedure cannot be called inside a transaction.', 1;

    -- Parameters -> locals. No statement below uses a parameter.
    DECLARE @TokenHash binary(32) = CAST(HASHBYTES('SHA2_256', @RememberToken) AS binary(32));
    DECLARE @ClientMachine nvarchar(64) = @Machine;

    DECLARE @Now datetime2(3) = SYSUTCDATETIME();
    DECLARE @AbsoluteHours int;
    SELECT @AbsoluteHours = SessionAbsoluteHours FROM dbo.AuthSettings WHERE SettingsId = 1;

    DECLARE @RememberId bigint, @UserId int, @Username nvarchar(50), @Role varchar(20), @Token binary(32),
            @ThrottleKey binary(32), @Locked bit;
    SELECT @RememberId = v.RememberId, @UserId = v.UserId,
           @ThrottleKey = CAST(HASHBYTES('SHA2_256', a.EnumerationSecret + CAST(v.UsernameKey AS varbinary(50))) AS binary(32))
    FROM internal.tvf_ValidRememberedLogin(@TokenHash, @Now) AS v
    JOIN dbo.AuthSettings AS a ON a.SettingsId = 1;

    -- A token that matches no valid remembered login: no transaction, nothing written.
    IF @RememberId IS NOT NULL
    BEGIN
    BEGIN TRY
        BEGIN TRANSACTION;

        -- Lock order (header): the account's throttle key, then its Users row. A deactivation
        -- or password change of the account waits for this call, or this call for it.
        SELECT @Locked = 1 FROM dbo.LoginThrottle WITH (UPDLOCK, HOLDLOCK) WHERE ThrottleKey = @ThrottleKey;
        SELECT @Locked = 1 FROM dbo.Users WITH (UPDLOCK, HOLDLOCK) WHERE UserId = @UserId;

        -- Checked again under the locks; the name and role are the account's current ones.
        SELECT @Username = v.Username, @Role = v.Role
        FROM internal.tvf_ValidRememberedLogin(@TokenHash, @Now) AS v
        WHERE v.RememberId = @RememberId;

        IF @Username IS NOT NULL
        BEGIN
            -- By its key; a row removed in between by usp_Remember_Forget gives no session.
            UPDATE dbo.RememberedLogins SET LastUsedAt = @Now WHERE RememberId = @RememberId AND TokenHash = @TokenHash;
            IF @@ROWCOUNT = 1
            BEGIN
                -- As in usp_Auth_Complete: 32 random bytes, only SHA2_256(token) stored.
                SET @Token = CAST(CRYPT_GEN_RANDOM(32) AS binary(32));
                DECLARE @SessionHash binary(32) = CAST(HASHBYTES('SHA2_256', @Token) AS binary(32));

                INSERT INTO dbo.Sessions (TokenHash, UserId, CreatedAt, LastSeenAt, ExpiresAt, RevokedAt, Machine)
                VALUES (@SessionHash, @UserId, @Now, @Now, DATEADD(hour, @AbsoluteHours, @Now), NULL, @ClientMachine);

                UPDATE dbo.Users SET LastLoginAt = @Now WHERE UserId = @UserId;

                INSERT INTO dbo.AuthAudit (OccurredAt, EventType, UsernameKey, UserId, Machine)
                SELECT @Now, 'SessionResumed', u.UsernameKey, u.UserId, @ClientMachine
                FROM dbo.Users AS u WHERE u.UserId = @UserId;
            END;
        END;

        COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH;
    END;

    -- A station that only ever resumes never runs the cleanup of usp_Auth_Begin: the same
    -- bounded, best-effort cleanup runs here, after a successful resume only (a token that
    -- matches nothing changes nothing). Short statements, no transaction, locked rows skipped.
    IF @Token IS NOT NULL
    BEGIN
    BEGIN TRY
        DECLARE @Retention int;
        SELECT @Retention = AuditRetentionDays FROM dbo.AuthSettings WHERE SettingsId = 1;

        DELETE TOP (200) FROM dbo.Sessions WITH (READPAST)
        WHERE ExpiresAt < DATEADD(day, -7, @Now);

        DELETE TOP (200) FROM dbo.AuthAudit WITH (READPAST)
        WHERE OccurredAt < DATEADD(day, -@Retention, @Now);

        -- 90 is RememberDays.
        DELETE TOP (200) FROM dbo.RememberedLogins WITH (READPAST)
        WHERE LastUsedAt <= DATEADD(day, -90, @Now);
    END TRY
    BEGIN CATCH
        -- Only a deadlock or lock timeout of the cleanup itself is ignored.
        IF ERROR_NUMBER() NOT IN (1205, 1222) THROW;
    END CATCH;
    END;

    IF @Token IS NOT NULL
        SELECT CAST(0 AS tinyint) AS Status, @Token AS SessionToken, @UserId AS UserId,
               @Username AS Username, @Role AS Role;
    ELSE
        SELECT CAST(1 AS tinyint) AS Status, CAST(NULL AS binary(32)) AS SessionToken, CAST(NULL AS int) AS UserId,
               CAST(NULL AS nvarchar(50)) AS Username, CAST(NULL AS varchar(20)) AS Role;
END;
GO

-- Removes the remembered login of the token, if there is one. Always Status 0: the caller only
-- needs to know the call ran. A token that matches nothing writes nothing.
CREATE PROCEDURE app.usp_Remember_Forget
    @RememberToken binary(32)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    -- Never inside a caller's transaction (see 002).
    SET IMPLICIT_TRANSACTIONS OFF;
    IF @@TRANCOUNT > 0
        THROW 50002, N'This procedure cannot be called inside a transaction.', 1;

    -- Parameters -> locals. No statement below uses a parameter.
    DECLARE @TokenHash binary(32) = CAST(HASHBYTES('SHA2_256', @RememberToken) AS binary(32));

    DELETE FROM dbo.RememberedLogins WHERE TokenHash = @TokenHash;

    SELECT CAST(0 AS tinyint) AS Status;
END;
GO

INSERT INTO dbo.SchemaVersion (Version, Description) VALUES (12, N'Staying signed in on a computer');
GO
