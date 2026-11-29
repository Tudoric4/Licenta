/*
    Migration 001 - authentication, sessions, login throttling and audit.
    Contract: docs/auth.md. Target: SQL Server 2019+ (Express).

    Runs in the current database. Batches are separated by GO on its own line; the runner
    (db/setup.ps1, test fixtures) executes all batches on one connection inside one
    transaction, so this file contains no BEGIN TRAN / COMMIT of its own.

    Security model (summary):
    - The client is untrusted: anyone holding the Windows account can open SSMS. Every
      security decision is therefore taken here, inside stored procedures.
    - Schemas app and internal are owned by dbo, like the tables. Ownership chaining means
      that when an app.* procedure touches a dbo table or calls an internal.* helper, no
      permission is checked on the inner object. The role licenta_app is granted EXECUTE on
      schema app only, so a member can call the procedures but cannot read or change any
      table, and cannot call internal.* directly.
    - No dynamic SQL anywhere: dynamic SQL breaks the ownership chain and invites injection.
*/

IF OBJECT_ID(N'dbo.SchemaVersion', N'U') IS NOT NULL
    THROW 50000, N'Migration 001 has already been applied to this database.', 1;
GO

CREATE SCHEMA app AUTHORIZATION dbo;
GO
CREATE SCHEMA internal AUTHORIZATION dbo;
GO

/* ------------------------------------------------------------------------------------------
   Tables
   UsernameKey columns use a binary collation: keys are validated ASCII upper case, and a
   binary comparison guarantees that no collation rule can make two different keys equal.
------------------------------------------------------------------------------------------ */

CREATE TABLE dbo.SchemaVersion
(
    Version     int            NOT NULL CONSTRAINT PK_SchemaVersion PRIMARY KEY,
    AppliedAt   datetime2(3)   NOT NULL CONSTRAINT DF_SchemaVersion_AppliedAt DEFAULT SYSUTCDATETIME(),
    Description nvarchar(200)  NOT NULL
);
GO

CREATE TABLE dbo.AuthSettings
(
    SettingsId             tinyint    NOT NULL CONSTRAINT PK_AuthSettings PRIMARY KEY
                                      CONSTRAINT CK_AuthSettings_SingleRow CHECK (SettingsId = 1),
    MaxFailedAttempts      tinyint    NOT NULL CONSTRAINT CK_AuthSettings_MaxFailedAttempts CHECK (MaxFailedAttempts BETWEEN 1 AND 100),
    BaseLockoutSeconds     int        NOT NULL CONSTRAINT CK_AuthSettings_BaseLockoutSeconds CHECK (BaseLockoutSeconds BETWEEN 1 AND 86400),
    MaxLockoutSeconds      int        NOT NULL CONSTRAINT CK_AuthSettings_MaxLockoutSeconds CHECK (MaxLockoutSeconds BETWEEN 1 AND 86400),
    FailureWindowSeconds   int        NOT NULL CONSTRAINT CK_AuthSettings_FailureWindowSeconds CHECK (FailureWindowSeconds BETWEEN 1 AND 604800),
    AttemptLifetimeSeconds int        NOT NULL CONSTRAINT CK_AuthSettings_AttemptLifetimeSeconds CHECK (AttemptLifetimeSeconds BETWEEN 1 AND 600),
    SessionIdleMinutes     int        NOT NULL CONSTRAINT CK_AuthSettings_SessionIdleMinutes CHECK (SessionIdleMinutes BETWEEN 1 AND 1440),
    SessionAbsoluteHours   int        NOT NULL CONSTRAINT CK_AuthSettings_SessionAbsoluteHours CHECK (SessionAbsoluteHours BETWEEN 1 AND 168),
    BcryptWorkFactor       tinyint    NOT NULL CONSTRAINT CK_AuthSettings_BcryptWorkFactor CHECK (BcryptWorkFactor BETWEEN 10 AND 31),
    -- Per-installation secret for fake salts of unknown usernames. Never returned by any procedure.
    EnumerationSecret      binary(32) NOT NULL,
    CONSTRAINT CK_AuthSettings_LockoutRange CHECK (MaxLockoutSeconds >= BaseLockoutSeconds),
    -- A throttle row must outlive the attempts it counted, or cleanup could forget them.
    CONSTRAINT CK_AuthSettings_WindowCoversAttempt CHECK (FailureWindowSeconds >= AttemptLifetimeSeconds)
);
GO

CREATE TABLE dbo.Users
(
    UserId            int           NOT NULL IDENTITY(1, 1) CONSTRAINT PK_Users PRIMARY KEY,
    Username          nvarchar(50)  NOT NULL,
    UsernameKey       varchar(50)   COLLATE Latin1_General_100_BIN2 NOT NULL,
    PasswordSalt      varchar(29)   COLLATE Latin1_General_100_BIN2 NOT NULL,
    PasswordVerifier  binary(32)    NOT NULL,
    Role              varchar(20)   COLLATE Latin1_General_100_BIN2 NOT NULL
                                    -- DATALENGTH = LEN rejects trailing spaces, which '=' and IN ignore.
                                    CONSTRAINT CK_Users_Role CHECK (Role IN ('Admin', 'Operator') AND DATALENGTH(Role) = LEN(Role)),
    IsActive          bit           NOT NULL CONSTRAINT DF_Users_IsActive DEFAULT (1),
    CreatedAt         datetime2(3)  NOT NULL CONSTRAINT DF_Users_CreatedAt DEFAULT SYSUTCDATETIME(),
    CreatedByUserId   int           NULL CONSTRAINT FK_Users_CreatedBy REFERENCES dbo.Users (UserId),
    PasswordChangedAt datetime2(3)  NOT NULL,
    LastLoginAt       datetime2(3)  NULL,
    CONSTRAINT UQ_Users_UsernameKey UNIQUE (UsernameKey)
);
GO

CREATE TABLE dbo.LoginThrottle
(
    UsernameKey   varchar(50)  COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT PK_LoginThrottle PRIMARY KEY,
    FailedCount   int          NOT NULL,   -- verifications handed out since the last pause / reset
    LockoutLevel  int          NOT NULL,   -- number of pauses so far; pause = Base * 2^level
    LastAttemptAt datetime2(3) NOT NULL,
    LockoutEnd    datetime2(3) NULL
);
GO
CREATE INDEX IX_LoginThrottle_LastAttemptAt ON dbo.LoginThrottle (LastAttemptAt);
GO

CREATE TABLE dbo.AuthAttempts
(
    AttemptId   uniqueidentifier NOT NULL CONSTRAINT PK_AuthAttempts PRIMARY KEY NONCLUSTERED,
    UsernameKey varchar(50)      COLLATE Latin1_General_100_BIN2 NOT NULL,
    UserId      int              NULL,      -- NULL when the username does not exist
    CreatedAt   datetime2(3)     NOT NULL,
    ConsumedAt  datetime2(3)     NULL
);
GO
CREATE CLUSTERED INDEX CX_AuthAttempts_CreatedAt ON dbo.AuthAttempts (CreatedAt);
GO

CREATE TABLE dbo.Sessions
(
    SessionId  bigint        NOT NULL IDENTITY(1, 1) CONSTRAINT PK_Sessions PRIMARY KEY,
    TokenHash  binary(32)    NOT NULL CONSTRAINT UQ_Sessions_TokenHash UNIQUE,   -- SHA2_256(token); the token itself is never stored
    UserId     int           NOT NULL CONSTRAINT FK_Sessions_Users REFERENCES dbo.Users (UserId),
    CreatedAt  datetime2(3)  NOT NULL,
    LastSeenAt datetime2(3)  NOT NULL,
    ExpiresAt  datetime2(3)  NOT NULL,
    RevokedAt  datetime2(3)  NULL,
    Machine    nvarchar(64)  NULL
);
GO
CREATE INDEX IX_Sessions_UserId ON dbo.Sessions (UserId) INCLUDE (RevokedAt);
GO
CREATE INDEX IX_Sessions_ExpiresAt ON dbo.Sessions (ExpiresAt);
GO

-- Never contains proofs, salts, verifiers or tokens.
CREATE TABLE dbo.AuthAudit
(
    AuditId     bigint        NOT NULL IDENTITY(1, 1) CONSTRAINT PK_AuthAudit PRIMARY KEY,
    OccurredAt  datetime2(3)  NOT NULL CONSTRAINT DF_AuthAudit_OccurredAt DEFAULT SYSUTCDATETIME(),
    EventType   varchar(30)   COLLATE Latin1_General_100_BIN2 NOT NULL
                              CONSTRAINT CK_AuthAudit_EventType CHECK (EventType IN
                                ('LoginSucceeded', 'LoginFailed', 'LoginThrottled', 'Logout',
                                 'FirstAdminCreated', 'UserCreated', 'PasswordChanged', 'UnauthorizedCall')),
    UsernameKey varchar(50)   COLLATE Latin1_General_100_BIN2 NULL,
    UserId      int           NULL,
    ActorUserId int           NULL,
    Machine     nvarchar(64)  NULL,
    DbLogin     nvarchar(128) NOT NULL CONSTRAINT DF_AuthAudit_DbLogin DEFAULT ORIGINAL_LOGIN()
);
GO
CREATE INDEX IX_AuthAudit_OccurredAt ON dbo.AuthAudit (OccurredAt);
GO

INSERT INTO dbo.AuthSettings
    (SettingsId, MaxFailedAttempts, BaseLockoutSeconds, MaxLockoutSeconds, FailureWindowSeconds,
     AttemptLifetimeSeconds, SessionIdleMinutes, SessionAbsoluteHours, BcryptWorkFactor, EnumerationSecret)
VALUES
    (1, 5, 60, 900, 900, 120, 60, 12, 12, CAST(CRYPT_GEN_RANDOM(32) AS binary(32)));
GO

/* ------------------------------------------------------------------------------------------
   internal: validation helpers
------------------------------------------------------------------------------------------ */

-- Returns the trimmed username if it is valid, otherwise NULL.
-- Rule: 3-50 characters from A-Z a-z 0-9 . _ - after trimming spaces at both ends.
-- The character class is checked under a binary collation, so letters with diacritics
-- (or full-width forms) never match the A-Z / a-z ranges. In the LIKE class, '-' comes first
-- right after '^' (SQL Server reads a '-' just before ']' as part of a range, not as a
-- literal), and '_' and '.' are literals inside brackets.
CREATE FUNCTION internal.ufn_NormalizeUsername (@Username nvarchar(100))
RETURNS nvarchar(50)
WITH SCHEMABINDING
AS
BEGIN
    DECLARE @Trimmed nvarchar(100) = TRIM(@Username);

    IF @Trimmed IS NULL
       OR DATALENGTH(@Trimmed) < 6       -- 3 UTF-16 code units
       OR DATALENGTH(@Trimmed) > 100     -- 50 UTF-16 code units
       OR @Trimmed COLLATE Latin1_General_100_BIN2 LIKE N'%[^-A-Za-z0-9._]%'
        RETURN NULL;

    RETURN CAST(@Trimmed AS nvarchar(50));
END;
GO

-- The comparison key of a username that already passed internal.ufn_NormalizeUsername.
CREATE FUNCTION internal.ufn_UsernameKey (@NormalizedUsername nvarchar(50))
RETURNS varchar(50)
WITH SCHEMABINDING
AS
BEGIN
    RETURN CAST(UPPER(@NormalizedUsername) COLLATE Latin1_General_100_BIN2 AS varchar(50));
END;
GO

-- 1 if @Salt is a BCrypt salt: $2a$ / $2b$ / $2y$, two-digit cost, $, 22 BCrypt base64
-- characters; exactly 29 characters. @MinCost (nullable) is the minimum accepted cost.
CREATE FUNCTION internal.ufn_IsValidSalt (@Salt varchar(29), @MinCost tinyint)
RETURNS bit
WITH SCHEMABINDING
AS
BEGIN
    IF @Salt IS NULL
       OR DATALENGTH(@Salt) <> 29
       OR @Salt COLLATE Latin1_General_100_BIN2 NOT LIKE
            '$2[aby]$[0-9][0-9]$' + REPLICATE(CAST('[./A-Za-z0-9]' AS varchar(max)), 22)
        RETURN 0;

    DECLARE @Cost tinyint = CAST(SUBSTRING(@Salt, 5, 2) AS tinyint);
    IF @Cost < 4 OR @Cost > 31 OR @Cost < ISNULL(@MinCost, 4)
        RETURN 0;

    RETURN 1;
END;
GO

-- 1 if @Proof is a 60-character BCrypt string that starts with exactly @Salt.
CREATE FUNCTION internal.ufn_IsValidProof (@Proof varchar(100), @Salt varchar(29))
RETURNS bit
WITH SCHEMABINDING
AS
BEGIN
    IF @Proof IS NULL OR @Salt IS NULL
       OR DATALENGTH(@Proof) <> 60
       OR DATALENGTH(@Salt) <> 29
       OR CAST(LEFT(@Proof, 29) AS varbinary(29)) <> CAST(@Salt AS varbinary(29))
       OR SUBSTRING(@Proof, 30, 31) COLLATE Latin1_General_100_BIN2 NOT LIKE
            REPLICATE(CAST('[./A-Za-z0-9]' AS varchar(max)), 31)
        RETURN 0;

    RETURN 1;
END;
GO

-- Cost of a stored salt (characters 5-6).
CREATE FUNCTION internal.ufn_SaltCost (@Salt varchar(29))
RETURNS tinyint
WITH SCHEMABINDING
AS
BEGIN
    RETURN TRY_CAST(SUBSTRING(@Salt, 5, 2) AS tinyint);
END;
GO

-- Whole seconds from @Now until @End, rounded up, at least 1.
CREATE FUNCTION internal.ufn_SecondsUntil (@Now datetime2(3), @End datetime2(3))
RETURNS int
WITH SCHEMABINDING
AS
BEGIN
    DECLARE @Ms bigint = DATEDIFF_BIG(millisecond, @Now, @End);
    RETURN CASE WHEN @Ms <= 1000 THEN 1 ELSE CAST((@Ms + 999) / 1000 AS int) END;
END;
GO

/* ------------------------------------------------------------------------------------------
   internal: fake salt
   For a username that does not exist, usp_Auth_Begin returns a fake salt so that the reply
   looks exactly like the reply for a real account (account enumeration protection). It is
   deterministic (same name -> same salt on every call, as a real salt would be) and keyed
   with the installation secret, so it cannot be predicted or told apart from outside.
   Format identical to BCrypt.Net-Next GenerateSalt: '$2a$' + cost + '$' + 22 characters.
   Characters 1-21 use the low 6 bits of hash bytes 1-21 (256 is a multiple of 64, so each is
   uniform). Character 22 carries only 2 significant bits in a real salt (16 bytes = 128 bits
   in 22 x 6 = 132 bits), so it is one of alphabet indexes 0, 16, 32, 48: '.', 'O', 'e', 'u'.
------------------------------------------------------------------------------------------ */
CREATE FUNCTION internal.ufn_FakeSalt (@UsernameKey varchar(50))
RETURNS varchar(29)
AS
BEGIN
    DECLARE @Alphabet char(64) = './ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789';
    DECLARE @Hash varbinary(32), @Cost tinyint;

    SELECT @Hash = HASHBYTES('SHA2_256', EnumerationSecret + CAST(@UsernameKey AS varbinary(50))),
           @Cost = BcryptWorkFactor
    FROM dbo.AuthSettings
    WHERE SettingsId = 1;

    DECLARE @Chars varchar(22) = '', @I int = 1;
    WHILE @I <= 21
    BEGIN
        SET @Chars += SUBSTRING(@Alphabet, (CAST(SUBSTRING(@Hash, @I, 1) AS tinyint) & 63) + 1, 1);
        SET @I += 1;
    END;
    SET @Chars += SUBSTRING(@Alphabet, (CAST(SUBSTRING(@Hash, 22, 1) AS tinyint) & 3) * 16 + 1, 1);

    RETURN '$2a$' + RIGHT('0' + CAST(@Cost AS varchar(2)), 2) + '$' + @Chars;
END;
GO

/* ------------------------------------------------------------------------------------------
   internal: sessions
------------------------------------------------------------------------------------------ */

-- The session for a token hash, if it is valid now: not revoked, not past ExpiresAt, active
-- within SessionIdleMinutes, and the user is active.
CREATE FUNCTION internal.tvf_ValidSession (@TokenHash binary(32), @Now datetime2(3))
RETURNS TABLE
AS
RETURN
    SELECT s.SessionId, u.UserId, u.Username, u.UsernameKey, u.Role, u.PasswordSalt
    FROM dbo.Sessions AS s
    JOIN dbo.Users AS u ON u.UserId = s.UserId
    JOIN dbo.AuthSettings AS a ON a.SettingsId = 1
    WHERE s.TokenHash = @TokenHash
      AND s.RevokedAt IS NULL
      AND s.ExpiresAt > @Now
      AND s.LastSeenAt > DATEADD(minute, -a.SessionIdleMinutes, @Now)
      AND u.IsActive = 1;
GO

/* ------------------------------------------------------------------------------------------
   internal: login throttling
   The counter is kept per typed username (normalized), whether or not the account exists,
   so real and unknown names behave identically.

   Why count-before-verify: a verification is counted when it is handed out (usp_Auth_Begin),
   not when it fails. The throttle row is read with UPDLOCK, HOLDLOCK inside a transaction, so
   concurrent callers for one name are serialized on that key (HOLDLOCK takes a key-range lock
   when the row does not exist yet, and RangeS-U locks are mutually exclusive, so two callers
   cannot both "insert the first row"). N parallel requests therefore get at most
   MaxFailedAttempts verifications between pauses, regardless of how fast they arrive.

   Lock order, to avoid deadlocks: every transaction that touches a throttle row locks it
   FIRST, before AuthAttempts, Users or Sessions.
------------------------------------------------------------------------------------------ */

CREATE FUNCTION internal.ufn_LockoutSeconds (@Level int)
RETURNS int
AS
BEGIN
    DECLARE @Base int, @Max int;
    SELECT @Base = BaseLockoutSeconds, @Max = MaxLockoutSeconds FROM dbo.AuthSettings WHERE SettingsId = 1;

    IF @Level >= 30 RETURN @Max;
    DECLARE @Seconds bigint = CAST(@Base AS bigint) * POWER(CAST(2 AS bigint), @Level);
    RETURN CASE WHEN @Seconds > @Max THEN @Max ELSE CAST(@Seconds AS int) END;
END;
GO

-- Starts a pause on an existing, already locked throttle row. Caller holds the transaction.
CREATE PROCEDURE internal.usp_Throttle_ImposePause
    @UsernameKey       varchar(50),
    @Now               datetime2(3),
    @CurrentLevel      int,
    @UserId            int,
    @RetryAfterSeconds int OUTPUT
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    IF @@TRANCOUNT = 0
        THROW 50001, N'internal.usp_Throttle_ImposePause must run inside a transaction.', 1;

    SET @RetryAfterSeconds = internal.ufn_LockoutSeconds(@CurrentLevel);

    UPDATE dbo.LoginThrottle
    SET FailedCount   = 0,
        LockoutLevel  = CASE WHEN @CurrentLevel >= 30 THEN 30 ELSE @CurrentLevel + 1 END,
        LastAttemptAt = @Now,
        LockoutEnd    = DATEADD(second, @RetryAfterSeconds, @Now)
    WHERE UsernameKey = @UsernameKey;

    -- Logged once per pause, not per rejected request, so an attacker cannot flood the audit.
    INSERT INTO dbo.AuthAudit (OccurredAt, EventType, UsernameKey, UserId)
    VALUES (@Now, 'LoginThrottled', @UsernameKey, @UserId);
END;
GO

-- Counts one verification for @UsernameKey if allowed. @Granted = 1: go ahead and verify.
-- @Granted = 0: paused, @RetryAfterSeconds says for how long. Caller holds the transaction.
CREATE PROCEDURE internal.usp_Throttle_Acquire
    @UsernameKey       varchar(50),
    @Now               datetime2(3),
    @UserId            int,
    @Granted           bit OUTPUT,
    @RetryAfterSeconds int OUTPUT
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    IF @@TRANCOUNT = 0
        THROW 50001, N'internal.usp_Throttle_Acquire must run inside a transaction.', 1;

    DECLARE @Max int, @Window int;
    SELECT @Max = MaxFailedAttempts, @Window = FailureWindowSeconds FROM dbo.AuthSettings WHERE SettingsId = 1;

    DECLARE @Exists bit = 0, @Failed int = 0, @Level int = 0,
            @LastAttempt datetime2(3), @LockEnd datetime2(3);

    SELECT @Exists = 1, @Failed = FailedCount, @Level = LockoutLevel,
           @LastAttempt = LastAttemptAt, @LockEnd = LockoutEnd
    FROM dbo.LoginThrottle WITH (UPDLOCK, HOLDLOCK)
    WHERE UsernameKey = @UsernameKey;

    SET @Granted = 0;
    SET @RetryAfterSeconds = NULL;

    -- Paused: nothing is counted.
    IF @Exists = 1 AND @LockEnd > @Now
    BEGIN
        SET @RetryAfterSeconds = internal.ufn_SecondsUntil(@Now, @LockEnd);
        RETURN;
    END;

    -- Quiet for FailureWindowSeconds since the last attempt and since the end of the last
    -- pause: forget the counter and the level.
    DECLARE @Cutoff datetime2(3) = DATEADD(second, -@Window, @Now);
    IF @Exists = 1 AND @LastAttempt <= @Cutoff AND (@LockEnd IS NULL OR @LockEnd <= @Cutoff)
        SELECT @Failed = 0, @Level = 0;

    -- MaxFailedAttempts verifications were already handed out: this request starts the pause.
    IF @Failed >= @Max
    BEGIN
        EXEC internal.usp_Throttle_ImposePause @UsernameKey, @Now, @Level, @UserId, @RetryAfterSeconds OUTPUT;
        RETURN;
    END;

    IF @Exists = 1
        UPDATE dbo.LoginThrottle
        SET FailedCount = @Failed + 1, LockoutLevel = @Level, LastAttemptAt = @Now, LockoutEnd = NULL
        WHERE UsernameKey = @UsernameKey;
    ELSE
        INSERT INTO dbo.LoginThrottle (UsernameKey, FailedCount, LockoutLevel, LastAttemptAt, LockoutEnd)
        VALUES (@UsernameKey, 1, 0, @Now, NULL);

    SET @Granted = 1;
END;
GO

-- Called after a failed verification that was counted by usp_Throttle_Acquire. If this was
-- the last allowed verification, the pause starts now and @RetryAfterSeconds is set.
CREATE PROCEDURE internal.usp_Throttle_RecordFailure
    @UsernameKey       varchar(50),
    @Now               datetime2(3),
    @UserId            int,
    @RetryAfterSeconds int OUTPUT
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    IF @@TRANCOUNT = 0
        THROW 50001, N'internal.usp_Throttle_RecordFailure must run inside a transaction.', 1;

    SET @RetryAfterSeconds = NULL;

    DECLARE @Max int;
    SELECT @Max = MaxFailedAttempts FROM dbo.AuthSettings WHERE SettingsId = 1;

    DECLARE @Exists bit = 0, @Failed int, @Level int, @LockEnd datetime2(3);
    SELECT @Exists = 1, @Failed = FailedCount, @Level = LockoutLevel, @LockEnd = LockoutEnd
    FROM dbo.LoginThrottle WITH (UPDLOCK, HOLDLOCK)
    WHERE UsernameKey = @UsernameKey;

    IF @Exists = 0 OR @LockEnd > @Now
        RETURN;

    IF @Failed >= @Max
        EXEC internal.usp_Throttle_ImposePause @UsernameKey, @Now, @Level, @UserId, @RetryAfterSeconds OUTPUT;
END;
GO

/* ------------------------------------------------------------------------------------------
   app: procedures callable by licenta_app
------------------------------------------------------------------------------------------ */

CREATE PROCEDURE app.usp_App_GetState
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    SELECT CAST(ISNULL((SELECT MAX(Version) FROM dbo.SchemaVersion), 0) AS int)            AS SchemaVersion,
           CAST(CASE WHEN EXISTS (SELECT 1 FROM dbo.Users) THEN 1 ELSE 0 END AS bit)      AS HasUsers,
           a.BcryptWorkFactor                                                             AS BcryptWorkFactor
    FROM dbo.AuthSettings AS a
    WHERE a.SettingsId = 1;
END;
GO

CREATE PROCEDURE app.usp_Auth_Begin
    @Username nvarchar(100)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Now datetime2(3) = SYSUTCDATETIME();
    DECLARE @Normalized nvarchar(50) = internal.ufn_NormalizeUsername(@Username);

    IF @Normalized IS NULL
    BEGIN
        -- Invalid input: the counter is not touched.
        SELECT CAST(2 AS tinyint) AS Status, CAST(NULL AS uniqueidentifier) AS AttemptId,
               CAST(NULL AS varchar(29)) AS Salt, CAST(NULL AS int) AS RetryAfterSeconds;
        RETURN;
    END;

    DECLARE @Key varchar(50) = internal.ufn_UsernameKey(@Normalized);

    -- Opportunistic cleanup, bounded and best effort. Each DELETE is its own short statement
    -- (no surrounding transaction) and skips locked rows, so it never holds locks that the
    -- login transaction below waits for.
    BEGIN TRY
        DECLARE @Window int;
        SELECT @Window = FailureWindowSeconds FROM dbo.AuthSettings WHERE SettingsId = 1;
        DECLARE @ThrottleCutoff datetime2(3) = DATEADD(second, -@Window, @Now);

        DELETE TOP (200) FROM dbo.AuthAttempts WITH (READPAST)
        WHERE CreatedAt < DATEADD(minute, -10, @Now);

        DELETE TOP (200) FROM dbo.LoginThrottle WITH (READPAST)
        WHERE LastAttemptAt <= @ThrottleCutoff
          AND (LockoutEnd IS NULL OR LockoutEnd <= @ThrottleCutoff)
          AND UsernameKey <> @Key;

        DELETE TOP (200) FROM dbo.Sessions WITH (READPAST)
        WHERE ExpiresAt < DATEADD(day, -7, @Now);
    END TRY
    BEGIN CATCH
        -- Only a deadlock or lock timeout of the cleanup itself is ignored.
        IF ERROR_NUMBER() NOT IN (1205, 1222) THROW;
    END CATCH;

    -- Real salt, or a stable fake one for an unknown name (see internal.ufn_FakeSalt).
    DECLARE @UserId int, @Salt varchar(29);
    SELECT @UserId = UserId, @Salt = PasswordSalt FROM dbo.Users WHERE UsernameKey = @Key;
    IF @UserId IS NULL
        SET @Salt = internal.ufn_FakeSalt(@Key);

    DECLARE @Granted bit, @RetryAfter int, @AttemptId uniqueidentifier = NULL;

    BEGIN TRY
        BEGIN TRANSACTION;

        EXEC internal.usp_Throttle_Acquire @Key, @Now, @UserId, @Granted OUTPUT, @RetryAfter OUTPUT;

        IF @Granted = 1
        BEGIN
            SET @AttemptId = NEWID();
            INSERT INTO dbo.AuthAttempts (AttemptId, UsernameKey, UserId, CreatedAt, ConsumedAt)
            VALUES (@AttemptId, @Key, @UserId, @Now, NULL);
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

CREATE PROCEDURE app.usp_Auth_Complete
    @AttemptId uniqueidentifier,
    @Proof     varchar(100),
    @Machine   nvarchar(64) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Now datetime2(3) = SYSUTCDATETIME();
    DECLARE @Lifetime int, @Factor tinyint, @AbsoluteHours int;
    SELECT @Lifetime = AttemptLifetimeSeconds, @Factor = BcryptWorkFactor, @AbsoluteHours = SessionAbsoluteHours
    FROM dbo.AuthSettings WHERE SettingsId = 1;

    DECLARE @Key varchar(50), @AttemptUserId int;
    SELECT @Key = UsernameKey, @AttemptUserId = UserId FROM dbo.AuthAttempts WHERE AttemptId = @AttemptId;

    IF @Key IS NULL
    BEGIN
        INSERT INTO dbo.AuthAudit (OccurredAt, EventType, Machine) VALUES (@Now, 'LoginFailed', @Machine);
        SELECT CAST(1 AS tinyint) AS Status, CAST(NULL AS binary(32)) AS SessionToken, CAST(NULL AS int) AS UserId,
               CAST(NULL AS nvarchar(50)) AS Username, CAST(NULL AS varchar(20)) AS Role,
               CAST(NULL AS bit) AS NeedsRehash, CAST(NULL AS int) AS RetryAfterSeconds;
        RETURN;
    END;

    DECLARE @Consumed int = 0, @UserId int, @Username nvarchar(50), @Role varchar(20), @Salt varchar(29),
            @Token binary(32), @RetryAfter int, @Locked bit;

    BEGIN TRY
        BEGIN TRANSACTION;

        -- Same lock order as usp_Auth_Begin: throttle key first.
        SELECT @Locked = 1 FROM dbo.LoginThrottle WITH (UPDLOCK, HOLDLOCK) WHERE UsernameKey = @Key;

        -- Single use: one atomic UPDATE claims the attempt; a second caller finds ConsumedAt set.
        UPDATE dbo.AuthAttempts
        SET ConsumedAt = @Now
        WHERE AttemptId = @AttemptId
          AND ConsumedAt IS NULL
          AND CreatedAt > DATEADD(second, -@Lifetime, @Now);
        SET @Consumed = @@ROWCOUNT;

        -- The verifier is compared inside the query; it never leaves the database.
        IF @Consumed = 1 AND @AttemptUserId IS NOT NULL
            SELECT @UserId = UserId, @Username = Username, @Role = Role, @Salt = PasswordSalt
            FROM dbo.Users
            WHERE UserId = @AttemptUserId
              AND UsernameKey = @Key
              AND IsActive = 1
              AND PasswordVerifier = CAST(HASHBYTES('SHA2_256', @Proof) AS binary(32));

        IF @UserId IS NOT NULL
        BEGIN
            -- 32 random bytes; only SHA2_256(token) is stored, the token is returned once.
            SET @Token = CAST(CRYPT_GEN_RANDOM(32) AS binary(32));

            INSERT INTO dbo.Sessions (TokenHash, UserId, CreatedAt, LastSeenAt, ExpiresAt, RevokedAt, Machine)
            VALUES (CAST(HASHBYTES('SHA2_256', @Token) AS binary(32)), @UserId, @Now, @Now,
                    DATEADD(hour, @AbsoluteHours, @Now), NULL, @Machine);

            UPDATE dbo.Users SET LastLoginAt = @Now WHERE UserId = @UserId;

            -- A successful login clears the counter and the level.
            DELETE FROM dbo.LoginThrottle WHERE UsernameKey = @Key;

            INSERT INTO dbo.AuthAudit (OccurredAt, EventType, UsernameKey, UserId, Machine)
            VALUES (@Now, 'LoginSucceeded', @Key, @UserId, @Machine);
        END
        ELSE
        BEGIN
            -- The attempt was counted in usp_Auth_Begin; here we only start the pause if this
            -- was the last allowed verification.
            IF @Consumed = 1
                EXEC internal.usp_Throttle_RecordFailure @Key, @Now, @AttemptUserId, @RetryAfter OUTPUT;

            INSERT INTO dbo.AuthAudit (OccurredAt, EventType, UsernameKey, UserId, Machine)
            VALUES (@Now, 'LoginFailed', @Key, @AttemptUserId, @Machine);
        END;

        COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH;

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

CREATE PROCEDURE app.usp_Auth_Logout
    @SessionToken binary(32)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Now datetime2(3) = SYSUTCDATETIME();
    DECLARE @Revoked TABLE (UserId int NOT NULL, Machine nvarchar(64) NULL);

    BEGIN TRY
        BEGIN TRANSACTION;

        UPDATE dbo.Sessions
        SET RevokedAt = @Now
        OUTPUT inserted.UserId, inserted.Machine INTO @Revoked (UserId, Machine)
        WHERE TokenHash = CAST(HASHBYTES('SHA2_256', @SessionToken) AS binary(32))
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

CREATE PROCEDURE app.usp_Session_Get
    @SessionToken binary(32)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Now datetime2(3) = SYSUTCDATETIME();

    -- One atomic statement: validates, touches LastSeenAt and returns the caller's own data.
    UPDATE s
    SET LastSeenAt = @Now
    OUTPUT v.UserId AS UserId, v.Username AS Username, v.Role AS Role, v.PasswordSalt AS PasswordSalt
    FROM dbo.Sessions AS s
    JOIN internal.tvf_ValidSession(CAST(HASHBYTES('SHA2_256', @SessionToken) AS binary(32)), @Now) AS v
        ON v.SessionId = s.SessionId;
END;
GO

CREATE PROCEDURE app.usp_Users_CreateFirstAdmin
    @Username nvarchar(100),
    @Salt     varchar(29),
    @Proof    varchar(100),
    @Machine  nvarchar(64) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Now datetime2(3) = SYSUTCDATETIME();
    DECLARE @Factor tinyint;
    SELECT @Factor = BcryptWorkFactor FROM dbo.AuthSettings WHERE SettingsId = 1;

    DECLARE @Normalized nvarchar(50) = internal.ufn_NormalizeUsername(@Username);
    DECLARE @Key varchar(50) = internal.ufn_UsernameKey(@Normalized);
    DECLARE @Status tinyint, @UserId int = NULL;

    BEGIN TRY
        BEGIN TRANSACTION;

        -- Exclusive table lock held to the end of the transaction: two simultaneous calls are
        -- serialized, so the "table is empty" check and the insert cannot interleave.
        IF EXISTS (SELECT 1 FROM dbo.Users WITH (TABLOCKX, HOLDLOCK))
        BEGIN
            SET @Status = 1;
            INSERT INTO dbo.AuthAudit (OccurredAt, EventType, UsernameKey, Machine)
            VALUES (@Now, 'UnauthorizedCall', @Key, @Machine);
        END
        ELSE IF @Normalized IS NULL
             OR internal.ufn_IsValidSalt(@Salt, @Factor) = 0
             OR internal.ufn_IsValidProof(@Proof, @Salt) = 0
            SET @Status = 2;
        ELSE
        BEGIN
            INSERT INTO dbo.Users (Username, UsernameKey, PasswordSalt, PasswordVerifier, Role, IsActive,
                                   CreatedAt, CreatedByUserId, PasswordChangedAt, LastLoginAt)
            VALUES (@Normalized, @Key, @Salt, CAST(HASHBYTES('SHA2_256', @Proof) AS binary(32)), 'Admin', 1,
                    @Now, NULL, @Now, NULL);
            SET @UserId = CAST(SCOPE_IDENTITY() AS int);
            SET @Status = 0;

            INSERT INTO dbo.AuthAudit (OccurredAt, EventType, UsernameKey, UserId, Machine)
            VALUES (@Now, 'FirstAdminCreated', @Key, @UserId, @Machine);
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

CREATE PROCEDURE app.usp_Users_Create
    @SessionToken binary(32),
    @Username     nvarchar(100),
    @Role         varchar(20),
    @Salt         varchar(29),
    @Proof        varchar(100)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Now datetime2(3) = SYSUTCDATETIME();
    DECLARE @Factor tinyint;
    SELECT @Factor = BcryptWorkFactor FROM dbo.AuthSettings WHERE SettingsId = 1;

    DECLARE @Normalized nvarchar(50) = internal.ufn_NormalizeUsername(@Username);
    DECLARE @Key varchar(50) = internal.ufn_UsernameKey(@Normalized);

    -- The role is read from the session, never taken from the client.
    DECLARE @ActorId int, @ActorRole varchar(20), @SessionId bigint;
    SELECT @ActorId = UserId, @ActorRole = Role, @SessionId = SessionId
    FROM internal.tvf_ValidSession(CAST(HASHBYTES('SHA2_256', @SessionToken) AS binary(32)), @Now);

    IF @ActorId IS NULL OR @ActorRole COLLATE Latin1_General_100_BIN2 <> 'Admin'
    BEGIN
        INSERT INTO dbo.AuthAudit (OccurredAt, EventType, UsernameKey, ActorUserId)
        VALUES (@Now, 'UnauthorizedCall', @Key, @ActorId);
        SELECT CAST(1 AS tinyint) AS Status, CAST(NULL AS int) AS UserId;
        RETURN;
    END;

    UPDATE dbo.Sessions SET LastSeenAt = @Now WHERE SessionId = @SessionId;

    IF @Normalized IS NULL
       OR @Role IS NULL
       OR @Role COLLATE Latin1_General_100_BIN2 NOT IN ('Admin', 'Operator')
       OR DATALENGTH(@Role) <> LEN(@Role)   -- 'Admin ' would otherwise compare equal to 'Admin'
       OR internal.ufn_IsValidSalt(@Salt, @Factor) = 0
       OR internal.ufn_IsValidProof(@Proof, @Salt) = 0
    BEGIN
        SELECT CAST(3 AS tinyint) AS Status, CAST(NULL AS int) AS UserId;
        RETURN;
    END;

    DECLARE @Status tinyint, @UserId int = NULL;

    BEGIN TRY
        BEGIN TRANSACTION;

        IF EXISTS (SELECT 1 FROM dbo.Users WITH (UPDLOCK, HOLDLOCK) WHERE UsernameKey = @Key)
            SET @Status = 2;
        ELSE
        BEGIN
            INSERT INTO dbo.Users (Username, UsernameKey, PasswordSalt, PasswordVerifier, Role, IsActive,
                                   CreatedAt, CreatedByUserId, PasswordChangedAt, LastLoginAt)
            VALUES (@Normalized, @Key, @Salt, CAST(HASHBYTES('SHA2_256', @Proof) AS binary(32)), @Role, 1,
                    @Now, @ActorId, @Now, NULL);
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

CREATE PROCEDURE app.usp_Users_SetOwnPassword
    @SessionToken binary(32),
    @CurrentProof varchar(100),
    @NewSalt      varchar(29),
    @NewProof     varchar(100)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Now datetime2(3) = SYSUTCDATETIME();
    DECLARE @Factor tinyint;
    SELECT @Factor = BcryptWorkFactor FROM dbo.AuthSettings WHERE SettingsId = 1;

    DECLARE @UserId int, @Key varchar(50), @SessionId bigint;
    SELECT @UserId = UserId, @Key = UsernameKey, @SessionId = SessionId
    FROM internal.tvf_ValidSession(CAST(HASHBYTES('SHA2_256', @SessionToken) AS binary(32)), @Now);

    IF @UserId IS NULL
    BEGIN
        INSERT INTO dbo.AuthAudit (OccurredAt, EventType) VALUES (@Now, 'UnauthorizedCall');
        SELECT CAST(1 AS tinyint) AS Status;
        RETURN;
    END;

    IF internal.ufn_IsValidSalt(LEFT(@CurrentProof, 29), NULL) = 0
       OR internal.ufn_IsValidProof(@CurrentProof, LEFT(@CurrentProof, 29)) = 0
       OR internal.ufn_IsValidSalt(@NewSalt, @Factor) = 0
       OR internal.ufn_IsValidProof(@NewProof, @NewSalt) = 0
    BEGIN
        SELECT CAST(3 AS tinyint) AS Status;
        RETURN;
    END;

    DECLARE @Status tinyint, @Granted bit, @RetryAfter int, @Match bit = 0;

    BEGIN TRY
        BEGIN TRANSACTION;

        -- A stolen session token is not enough: the current password is required, and each
        -- check counts on the same throttle as a login (counted before verifying).
        EXEC internal.usp_Throttle_Acquire @Key, @Now, @UserId, @Granted OUTPUT, @RetryAfter OUTPUT;

        IF @Granted = 1
            SELECT @Match = 1
            FROM dbo.Users WITH (UPDLOCK)
            WHERE UserId = @UserId
              AND IsActive = 1
              AND PasswordVerifier = CAST(HASHBYTES('SHA2_256', @CurrentProof) AS binary(32));

        IF @Match = 1
        BEGIN
            UPDATE dbo.Users
            SET PasswordSalt = @NewSalt,
                PasswordVerifier = CAST(HASHBYTES('SHA2_256', @NewProof) AS binary(32)),
                PasswordChangedAt = @Now
            WHERE UserId = @UserId;

            -- Every other session of this user ends; the caller's session stays.
            UPDATE dbo.Sessions
            SET RevokedAt = @Now
            WHERE UserId = @UserId AND SessionId <> @SessionId AND RevokedAt IS NULL;

            UPDATE dbo.Sessions SET LastSeenAt = @Now WHERE SessionId = @SessionId;

            DELETE FROM dbo.LoginThrottle WHERE UsernameKey = @Key;

            INSERT INTO dbo.AuthAudit (OccurredAt, EventType, UsernameKey, UserId, ActorUserId)
            VALUES (@Now, 'PasswordChanged', @Key, @UserId, @UserId);
            SET @Status = 0;
        END
        ELSE
        BEGIN
            IF @Granted = 1
                EXEC internal.usp_Throttle_RecordFailure @Key, @Now, @UserId, @RetryAfter OUTPUT;

            INSERT INTO dbo.AuthAudit (OccurredAt, EventType, UsernameKey, UserId, ActorUserId)
            VALUES (@Now, 'LoginFailed', @Key, @UserId, @UserId);
            SET @Status = 2;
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
   Permissions: EXECUTE on schema app, nothing else.
------------------------------------------------------------------------------------------ */
CREATE ROLE licenta_app AUTHORIZATION dbo;
GO
GRANT EXECUTE ON SCHEMA::app TO licenta_app;
GO

INSERT INTO dbo.SchemaVersion (Version, Description)
VALUES (1, N'Authentication, sessions, login throttling and audit');
GO
