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
    - Parameters never reach a query. SQL Server stores the sniffed value of every parameter
      a statement uses in the plan (plan cache, and Query Store, which is persisted in the
      database file). A proof or session token would therefore end up at rest. Every app.*
      procedure first copies its parameters into local variables with plain DECLARE
      assignments (secrets only as SHA2_256 hashes or as checked flags), and from then on
      only the locals are used. Local variables are not sniffed. The same holds for the
      typed username, which may be a password typed in the wrong field: helpers that run a
      query never take a name as a parameter.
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
    -- Upper bound matters: a huge cost in a stored salt would make every client that tries
    -- that username burn CPU for hours.
    BcryptWorkFactor       tinyint    NOT NULL CONSTRAINT CK_AuthSettings_BcryptWorkFactor CHECK (BcryptWorkFactor BETWEEN 10 AND 16),
    AuditRetentionDays     int        NOT NULL CONSTRAINT CK_AuthSettings_AuditRetentionDays CHECK (AuditRetentionDays BETWEEN 30 AND 3650),
    -- Per-installation secret for fake salts and throttle keys. Never returned by any procedure.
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

-- Keyed by SHA2_256(EnumerationSecret + UsernameKey): the typed name is not kept, so a
-- password typed into the username field does not end up in the table.
CREATE TABLE dbo.LoginThrottle
(
    ThrottleKey   binary(32)   NOT NULL CONSTRAINT PK_LoginThrottle PRIMARY KEY,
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
    ThrottleKey binary(32)       NOT NULL,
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
    Machine    nvarchar(64)  NULL        -- sent by the client, not trustworthy
);
GO
CREATE INDEX IX_Sessions_UserId ON dbo.Sessions (UserId) INCLUDE (RevokedAt);
GO
CREATE INDEX IX_Sessions_ExpiresAt ON dbo.Sessions (ExpiresAt);
GO

-- Only events tied to an existing account or a valid session are written, so callers
-- cannot flood this table. Never contains proofs, salts, verifiers, tokens or typed names.
CREATE TABLE dbo.AuthAudit
(
    AuditId     bigint        NOT NULL IDENTITY(1, 1) CONSTRAINT PK_AuthAudit PRIMARY KEY,
    OccurredAt  datetime2(3)  NOT NULL CONSTRAINT DF_AuthAudit_OccurredAt DEFAULT SYSUTCDATETIME(),
    EventType   varchar(30)   COLLATE Latin1_General_100_BIN2 NOT NULL
                              CONSTRAINT CK_AuthAudit_EventType CHECK (EventType IN
                                ('LoginSucceeded', 'LoginFailed', 'LoginThrottled', 'Logout',
                                 'FirstAdminCreated', 'UserCreated', 'PasswordChanged', 'UnauthorizedCall')),
    UsernameKey varchar(50)   COLLATE Latin1_General_100_BIN2 NULL,   -- existing accounts only
    UserId      int           NULL,
    ActorUserId int           NULL,
    Machine     nvarchar(64)  NULL,      -- sent by the client, not trustworthy
    DbLogin     nvarchar(128) NOT NULL CONSTRAINT DF_AuthAudit_DbLogin DEFAULT ORIGINAL_LOGIN()
);
GO
CREATE INDEX IX_AuthAudit_OccurredAt ON dbo.AuthAudit (OccurredAt);
GO
-- Makes the "one UnauthorizedCall per actor per minute" check a single seek.
CREATE INDEX IX_AuthAudit_Actor_Event ON dbo.AuthAudit (ActorUserId, EventType, OccurredAt);
GO

INSERT INTO dbo.AuthSettings
    (SettingsId, MaxFailedAttempts, BaseLockoutSeconds, MaxLockoutSeconds, FailureWindowSeconds,
     AttemptLifetimeSeconds, SessionIdleMinutes, SessionAbsoluteHours, BcryptWorkFactor,
     AuditRetentionDays, EnumerationSecret)
VALUES
    (1, 5, 60, 900, 900, 120, 60, 12, 12, 365, CAST(CRYPT_GEN_RANDOM(32) AS binary(32)));
GO

/* ------------------------------------------------------------------------------------------
   internal: helpers. None of them runs a query on a name, a proof or a token passed in, so
   none of those can be captured in a plan (see the header).
------------------------------------------------------------------------------------------ */

-- Returns the trimmed username if it is valid, otherwise NULL. Expression-only (no query).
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

-- 1 if @Salt is a BCrypt salt: $2a$ / $2b$ / $2y$, two-digit cost 10-16, $, 22 BCrypt
-- base64 characters; exactly 29 characters. @RequiredCost (nullable): the cost must equal it
-- (used for new passwords, which must use exactly BcryptWorkFactor).
CREATE FUNCTION internal.ufn_IsValidSalt (@Salt varchar(29), @RequiredCost tinyint)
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
    IF @Cost < 10 OR @Cost > 16 OR @Cost <> ISNULL(@RequiredCost, @Cost)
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
   The caller passes @Hash = SHA2_256(EnumerationSecret + 'fake-salt:' + UsernameKey); the
   label keeps it independent of the throttle key, which hashes the same secret and name.
   Format identical to BCrypt.Net-Next GenerateSalt: '$2a$' + cost + '$' + 22 characters.
   Characters 1-21 use the low 6 bits of hash bytes 1-21 (256 is a multiple of 64, so each is
   uniform). Character 22 carries only 2 significant bits in a real salt (16 bytes = 128 bits
   in 22 x 6 = 132 bits), so it is one of alphabet indexes 0, 16, 32, 48: '.', 'O', 'e', 'u'.
------------------------------------------------------------------------------------------ */
CREATE FUNCTION internal.ufn_FakeSaltFromHash (@Hash binary(32), @Cost tinyint)
RETURNS varchar(29)
WITH SCHEMABINDING
AS
BEGIN
    DECLARE @Alphabet char(64) = './ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789';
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
-- within SessionIdleMinutes, and the user is active. Inline: expanded into the caller's
-- query, where @TokenHash is the caller's local variable.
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

   Audit: a pause is logged (once) only when @UserId names an existing account.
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
    @ThrottleKey       binary(32),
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
    WHERE ThrottleKey = @ThrottleKey;

    -- Once per pause, and only for an existing account (no row for unknown names).
    INSERT INTO dbo.AuthAudit (OccurredAt, EventType, UsernameKey, UserId)
    SELECT @Now, 'LoginThrottled', u.UsernameKey, u.UserId
    FROM dbo.Users AS u
    WHERE u.UserId = @UserId;
END;
GO

-- Counts one verification for @ThrottleKey if allowed. @Granted = 1: go ahead and verify.
-- @Granted = 0: paused, @RetryAfterSeconds says for how long. Caller holds the transaction.
CREATE PROCEDURE internal.usp_Throttle_Acquire
    @ThrottleKey       binary(32),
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
    WHERE ThrottleKey = @ThrottleKey;

    SET @Granted = 0;
    SET @RetryAfterSeconds = NULL;

    -- Paused: nothing is counted.
    IF @Exists = 1 AND @LockEnd > @Now
    BEGIN
        SET @RetryAfterSeconds = internal.ufn_SecondsUntil(@Now, @LockEnd);
        RETURN;
    END;

    -- Quiet for FailureWindowSeconds since the last attempt and since the end of the last
    -- pause (whichever is later): forget the counter and the level.
    DECLARE @Cutoff datetime2(3) = DATEADD(second, -@Window, @Now);
    IF @Exists = 1 AND @LastAttempt <= @Cutoff AND (@LockEnd IS NULL OR @LockEnd <= @Cutoff)
        SELECT @Failed = 0, @Level = 0;

    -- MaxFailedAttempts verifications were already handed out: this request starts the pause.
    IF @Failed >= @Max
    BEGIN
        EXEC internal.usp_Throttle_ImposePause @ThrottleKey, @Now, @Level, @UserId, @RetryAfterSeconds OUTPUT;
        RETURN;
    END;

    IF @Exists = 1
        UPDATE dbo.LoginThrottle
        SET FailedCount = @Failed + 1, LockoutLevel = @Level, LastAttemptAt = @Now, LockoutEnd = NULL
        WHERE ThrottleKey = @ThrottleKey;
    ELSE
        INSERT INTO dbo.LoginThrottle (ThrottleKey, FailedCount, LockoutLevel, LastAttemptAt, LockoutEnd)
        VALUES (@ThrottleKey, 1, 0, @Now, NULL);

    SET @Granted = 1;
END;
GO

-- Called after a failed verification that was counted by usp_Throttle_Acquire. If this was
-- the last allowed verification, the pause starts now and @RetryAfterSeconds is set.
CREATE PROCEDURE internal.usp_Throttle_RecordFailure
    @ThrottleKey       binary(32),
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
    WHERE ThrottleKey = @ThrottleKey;

    IF @Exists = 0 OR @LockEnd > @Now
        RETURN;

    IF @Failed >= @Max
        EXEC internal.usp_Throttle_ImposePause @ThrottleKey, @Now, @Level, @UserId, @RetryAfterSeconds OUTPUT;
END;
GO

/* ------------------------------------------------------------------------------------------
   app: procedures callable by licenta_app
   Each one starts by copying its parameters into locals (see the header); below that line no
   parameter is used. Proof format checks are plain expressions in those DECLAREs, so the
   proof is never handed to a function.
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

CREATE PROCEDURE app.usp_Auth_Complete
    @AttemptId uniqueidentifier,
    @Proof     varchar(100),
    @Machine   nvarchar(64) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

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

CREATE PROCEDURE app.usp_Auth_Logout
    @SessionToken binary(32)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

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

CREATE PROCEDURE app.usp_Session_Get
    @SessionToken binary(32)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    -- Parameters -> locals. No statement below uses a parameter.
    DECLARE @TokenHash binary(32) = CAST(HASHBYTES('SHA2_256', @SessionToken) AS binary(32));

    DECLARE @Now datetime2(3) = SYSUTCDATETIME();

    -- One atomic statement: validates, touches LastSeenAt and returns the caller's own data.
    UPDATE s
    SET LastSeenAt = @Now
    OUTPUT v.UserId AS UserId, v.Username AS Username, v.Role AS Role, v.PasswordSalt AS PasswordSalt
    FROM dbo.Sessions AS s
    JOIN internal.tvf_ValidSession(@TokenHash, @Now) AS v ON v.SessionId = s.SessionId;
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

    DECLARE @Status tinyint, @UserId int = NULL;

    BEGIN TRY
        BEGIN TRANSACTION;

        IF EXISTS (SELECT 1 FROM dbo.Users WITH (UPDLOCK, HOLDLOCK) WHERE UsernameKey = @Key)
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

CREATE PROCEDURE app.usp_Users_SetOwnPassword
    @SessionToken binary(32),
    @CurrentProof varchar(100),
    @NewSalt      varchar(29),
    @NewProof     varchar(100)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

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
