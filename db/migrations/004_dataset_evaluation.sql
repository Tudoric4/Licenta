/*
    Migration 004 - dataset evaluation: per-project quality thresholds, the dataset stamp and the
    stored evaluation reports.
    Contract: docs/evaluare-dataset.md, section "Baza de date (migrarea 004)". Target: SQL Server
    2019+ (Express). Requires migration 003.

    Runs in the current database. Batches are separated by GO on its own line; the runner
    (db/setup.ps1, test fixtures) executes all batches on one connection inside one
    transaction, so this file contains no BEGIN TRAN / COMMIT of its own. It applies on top of a
    database at version 3 that already holds data: existing projects get the default thresholds.

    Security model: unchanged from 001, 002 and 003 (see their headers).
    - Every procedure requires a valid session with the Admin role (internal.usp_Session_RequireAdmin,
      from the session token); write procedures check again, inside their transaction and under
      their locks, that the caller is still an active Admin with a valid session.
    - dbo.DatasetEvaluations and internal.ufn_DatasetStamp get no grant: licenta_app (EXECUTE on
      schema app only) reaches them only through ownership chaining. The new procedures are in
      schema app, covered by the existing GRANT EXECUTE ON SCHEMA::app TO licenta_app.
    - No dynamic SQL. No OPTION (RECOMPILE). Parameters are copied into locals in the first
      DECLAREs (the session token only as its SHA2_256 hash); no statement uses a parameter.
    - No procedure runs inside a caller's transaction (THROW 50002), as in 002.
    - dbo.DatasetEvaluations is written only by an Admin, and its growth is bounded: the newest
      50 evaluations of each project are kept, older ones are deleted by the same transaction.

    The database does not trust the report. It cannot check the findings (they come from the ML
    server through an Admin's client), but it does check, in the procedure (status 2) and again
    in CHECK constraints, that the verdict agrees with the numbers of errors and warnings, that
    the score respects the cap of its verdict and that the report is JSON of bounded size. The
    image counts of an evaluation are counted here, never received. A verdict that allows
    training (yellow, green) is refused (5) while the database itself sees, under the project
    lock, any of the following (each of them is an error of the contract, so the only consistent
    verdict is red):
    - fewer OK images than the project's MinOkImages;
    - no active defect type;
    - fewer images with a mask (a row in dbo.Annotations) than MinImagesPerDefectType: every
      active type needs that many marked pictures, so fewer marked pictures in total can never
      be enough;
    - OK images, none of them in the test part;
    - defect images, none of them in the test part.

    Dataset stamp (internal.ufn_DatasetStamp). SHA-256 over a canonical text: a version tag, the
    project id, the three thresholds, TestPercent, the region of interest, the defect types
    (ClassIndex, IsActive; by ClassIndex) and the images (ImageId, Label, Split, MaskKey; by
    ImageId). Every value is an integer converted with CONVERT(varchar), a GUID converted to its
    fixed 36-character form, or a fixed code from a closed list (Label, Split); none of these
    conversions depends on the session's language or date settings. Fields are separated by
    characters that no value can contain, and each list is preceded by its length, so two
    different states can never produce the same text. Names and descriptions are not part of it.

    Lock order: the rule of 003 holds. Every procedure here that reads or writes a project's
    dataset state first takes the update lock (UPDLOCK, HOLDLOCK) on the project's row in
    dbo.Projects, the lock every dataset-changing procedure of 003 takes first. While it is held
    no change to that project's defect types, images or annotations can be in progress or start,
    so the stamp computed under it describes one committed state, and in
    usp_DatasetEvaluations_Save no change can slip in between the comparison and the insert.
    dbo.DatasetEvaluations is touched only after that lock.
*/

IF OBJECT_ID(N'dbo.SchemaVersion', N'U') IS NULL
    THROW 50000, N'Migration 004 requires migration 003, which has not been applied to this database.', 1;
IF NOT EXISTS (SELECT 1 FROM dbo.SchemaVersion WHERE Version = 3)
    THROW 50000, N'Migration 004 requires migration 003, which has not been applied to this database.', 1;
IF EXISTS (SELECT 1 FROM dbo.SchemaVersion WHERE Version >= 4)
    THROW 50000, N'Migration 004 has already been applied to this database.', 1;
GO

/* ------------------------------------------------------------------------------------------
   Tables
------------------------------------------------------------------------------------------ */

-- NOT NULL with a default: existing rows receive the default.
ALTER TABLE dbo.Projects ADD
    MinOkImages            int      NOT NULL CONSTRAINT DF_Projects_MinOkImages DEFAULT (100),
    MinImagesPerDefectType int      NOT NULL CONSTRAINT DF_Projects_MinImagesPerDefectType DEFAULT (30),
    TargetAccuracyPermille smallint NOT NULL CONSTRAINT DF_Projects_TargetAccuracyPermille DEFAULT (990);
GO

-- A separate batch: the new columns are not visible to the batch that adds them.
ALTER TABLE dbo.Projects WITH CHECK ADD
    CONSTRAINT CK_Projects_MinOkImages CHECK (MinOkImages BETWEEN 10 AND 100000),
    CONSTRAINT CK_Projects_MinImagesPerDefectType CHECK (MinImagesPerDefectType BETWEEN 5 AND 100000),
    CONSTRAINT CK_Projects_TargetAccuracyPermille CHECK (TargetAccuracyPermille BETWEEN 900 AND 999);
GO

CREATE TABLE dbo.DatasetEvaluations
(
    EvaluationId    bigint         NOT NULL IDENTITY(1, 1) CONSTRAINT PK_DatasetEvaluations PRIMARY KEY,
    ProjectId       int            NOT NULL CONSTRAINT FK_DatasetEvaluations_Projects REFERENCES dbo.Projects (ProjectId),
    -- The dataset state the evaluation describes (internal.ufn_DatasetStamp at save time).
    DatasetStamp    binary(32)     NOT NULL,
    Score           tinyint        NOT NULL CONSTRAINT CK_DatasetEvaluations_Score CHECK (Score BETWEEN 0 AND 100),
    -- DATALENGTH = LEN rejects trailing spaces, which '=' and IN ignore.
    Verdict         varchar(6)     COLLATE Latin1_General_100_BIN2 NOT NULL
                                   CONSTRAINT CK_DatasetEvaluations_Verdict CHECK (Verdict IN ('red', 'yellow', 'green') AND DATALENGTH(Verdict) = LEN(Verdict)),
    ErrorCount      int            NOT NULL CONSTRAINT CK_DatasetEvaluations_ErrorCount CHECK (ErrorCount >= 0),
    WarningCount    int            NOT NULL CONSTRAINT CK_DatasetEvaluations_WarningCount CHECK (WarningCount >= 0),
    -- Counted by the database at save time, never received from the client.
    ImageCount      int            NOT NULL CONSTRAINT CK_DatasetEvaluations_ImageCount CHECK (ImageCount >= 0),
    OkCount         int            NOT NULL CONSTRAINT CK_DatasetEvaluations_OkCount CHECK (OkCount >= 0),
    DefectCount     int            NOT NULL CONSTRAINT CK_DatasetEvaluations_DefectCount CHECK (DefectCount >= 0),
    TestCount       int            NOT NULL CONSTRAINT CK_DatasetEvaluations_TestCount CHECK (TestCount >= 0),
    DurationMs      int            NOT NULL CONSTRAINT CK_DatasetEvaluations_DurationMs CHECK (DurationMs >= 0),
    -- The licenta_ml version: 1-20 characters among digits, ASCII letters and . + _ -
    EngineVersion   varchar(20)    COLLATE Latin1_General_100_BIN2 NOT NULL
                                   CONSTRAINT CK_DatasetEvaluations_EngineVersion CHECK (
                                       DATALENGTH(EngineVersion) BETWEEN 1 AND 20
                                       AND EngineVersion NOT LIKE '%[^0-9A-Za-z.+_-]%'),
    -- JSON, at most 262144 UTF-16 code units (the unit of .NET string.Length).
    Report          nvarchar(max)  NOT NULL
                                   CONSTRAINT CK_DatasetEvaluations_Report CHECK (DATALENGTH(Report) <= 524288 AND ISJSON(Report) = 1),
    CreatedByUserId int            NOT NULL CONSTRAINT FK_DatasetEvaluations_CreatedBy REFERENCES dbo.Users (UserId),
    CreatedAt       datetime2(3)   NOT NULL,
    -- The verdict follows from the findings: red exactly when there is an error, yellow exactly
    -- when there is no error but a warning, green otherwise.
    CONSTRAINT CK_DatasetEvaluations_VerdictCounts CHECK (
        (Verdict = 'red' AND ErrorCount > 0)
        OR (Verdict = 'yellow' AND ErrorCount = 0 AND WarningCount > 0)
        OR (Verdict = 'green' AND ErrorCount = 0 AND WarningCount = 0)),
    -- The score is capped by the verdict.
    CONSTRAINT CK_DatasetEvaluations_ScoreCap CHECK (
        (Verdict = 'red' AND Score <= 49)
        OR (Verdict = 'yellow' AND Score <= 89)
        OR Verdict = 'green'),
    -- Every image is OK or defect; the test part is a part of them. bigint: no overflow.
    CONSTRAINT CK_DatasetEvaluations_Counts CHECK (
        CAST(OkCount AS bigint) + DefectCount = ImageCount AND TestCount <= ImageCount)
);
GO
-- The history of a project, newest first: one seek; also the retention delete.
CREATE INDEX IX_DatasetEvaluations_Project ON dbo.DatasetEvaluations (ProjectId, EvaluationId DESC);
GO

/* ------------------------------------------------------------------------------------------
   internal: the dataset stamp
------------------------------------------------------------------------------------------ */

-- SHA-256 of the canonical description of everything that can change the result of an
-- evaluation (see the header). NULL for a project that does not exist.
-- The text is built as varchar(max): HASHBYTES then hashes all of it, beyond 8000 bytes, and
-- STRING_AGG gets a varchar(max) argument so that it does not stop at 8000 bytes either.
-- INLINE = OFF: computed once per call, as written, never expanded into the calling query.
-- Callers hold the update lock on the project's row (see the header), so the three reads below
-- see one committed state.
CREATE FUNCTION internal.ufn_DatasetStamp (@ProjectId int)
RETURNS binary(32)
WITH SCHEMABINDING, INLINE = OFF
AS
BEGIN
    DECLARE @Id int = @ProjectId;
    DECLARE @Head varchar(max) = NULL;

    SELECT @Head = CONCAT(
        CAST('licenta-dataset-stamp-v1' AS varchar(max)),
        '|P', CONVERT(varchar(11), p.ProjectId),
        '|K', CONVERT(varchar(11), p.MinOkImages),
        ',', CONVERT(varchar(11), p.MinImagesPerDefectType),
        ',', CONVERT(varchar(11), p.TargetAccuracyPermille),
        '|S', CONVERT(varchar(11), p.TestPercent),
        '|R', CASE WHEN p.RoiX IS NULL THEN 'none'
                   ELSE CONCAT(CONVERT(varchar(11), p.RoiX), ',', CONVERT(varchar(11), p.RoiY), ',',
                               CONVERT(varchar(11), p.RoiWidth), ',', CONVERT(varchar(11), p.RoiHeight)) END)
    FROM dbo.Projects AS p
    WHERE p.ProjectId = @Id;

    IF @Head IS NULL
        RETURN NULL;

    DECLARE @Types varchar(max), @TypeCount int;
    SELECT @TypeCount = COUNT(*),
           @Types = STRING_AGG(CAST(CONCAT(CONVERT(varchar(3), t.ClassIndex), ':', CASE WHEN t.IsActive = 1 THEN '1' ELSE '0' END) AS varchar(max)), ',')
                    WITHIN GROUP (ORDER BY t.ClassIndex)
    FROM dbo.DefectTypes AS t
    WHERE t.ProjectId = @Id;

    -- Label and Split are codes from closed lists (CHECK constraints); MaskKey is a GUID in its
    -- fixed 36-character form (upper case, with hyphens), '-' when the image has no mask.
    DECLARE @Images varchar(max), @ImageCount int;
    SELECT @ImageCount = COUNT(*),
           @Images = STRING_AGG(CAST(CONCAT(CONVERT(varchar(20), i.ImageId), ',',
                                            CASE i.Label WHEN 'ok' THEN 'ok' WHEN 'defect' THEN 'defect' ELSE '?' END, ',',
                                            CASE i.Split WHEN 'train' THEN 'train' WHEN 'test' THEN 'test' ELSE '?' END, ',',
                                            -- varchar, not char: ISNULL takes the type of its first
                                            -- argument, and char(36) would pad the '-' with spaces.
                                            ISNULL(CONVERT(varchar(36), a.MaskKey), '-')) AS varchar(max)), ';')
                     WITHIN GROUP (ORDER BY i.ImageId)
    FROM dbo.Images AS i
    LEFT JOIN dbo.Annotations AS a ON a.ImageId = i.ImageId
    WHERE i.ProjectId = @Id;

    DECLARE @Text varchar(max) = CONCAT(
        @Head,
        '|T', CONVERT(varchar(11), @TypeCount), ':', ISNULL(@Types, ''),
        '|I', CONVERT(varchar(11), @ImageCount), ':', ISNULL(@Images, ''),
        '|end');

    RETURN CAST(HASHBYTES('SHA2_256', @Text) AS binary(32));
END;
GO

/* ------------------------------------------------------------------------------------------
   app: projects (re-created / new)
   Check order (docs/dataset.md): authorization (1), input (2), existence (4), archived (6),
   then conflict (5).
------------------------------------------------------------------------------------------ */

-- Body of 003, plus the three thresholds after the existing columns.
ALTER PROCEDURE app.usp_Projects_List
    @SessionToken    binary(32),
    @IncludeArchived bit
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    -- Never inside a caller's transaction (see the header of 002).
    SET IMPLICIT_TRANSACTIONS OFF;
    IF @@TRANCOUNT > 0
        THROW 50002, N'This procedure cannot be called inside a transaction.', 1;

    -- Parameters -> locals. No statement below uses a parameter.
    DECLARE @TokenHash binary(32) = CAST(HASHBYTES('SHA2_256', @SessionToken) AS binary(32));
    DECLARE @WithArchived bit = @IncludeArchived;

    DECLARE @Now datetime2(3) = SYSUTCDATETIME();

    DECLARE @ActorId int, @ActorKey varchar(50);
    EXEC internal.usp_Session_RequireAdmin @TokenHash, @Now, @ActorId OUTPUT, @ActorKey OUTPUT;

    IF @ActorId IS NULL
    BEGIN
        SELECT CAST(1 AS tinyint) AS Status;
        RETURN;
    END;

    IF @WithArchived IS NULL
    BEGIN
        SELECT CAST(2 AS tinyint) AS Status;
        RETURN;
    END;

    SELECT CAST(0 AS tinyint) AS Status;

    SELECT p.ProjectId, p.Name, p.Description, p.IsArchived, p.StorageKey, p.TestPercent,
           p.RoiX, p.RoiY, p.RoiWidth, p.RoiHeight, p.CreatedAt,
           c.ImageCount, c.OkCount, c.DefectCount, c.TestCount, c.AnnotatedCount,
           p.MinOkImages, p.MinImagesPerDefectType, p.TargetAccuracyPermille
    FROM dbo.Projects AS p
    CROSS APPLY (
        SELECT CAST(COUNT(*) AS int) AS ImageCount,
               CAST(ISNULL(SUM(CASE WHEN i.Label = 'ok' THEN 1 ELSE 0 END), 0) AS int) AS OkCount,
               CAST(ISNULL(SUM(CASE WHEN i.Label = 'defect' THEN 1 ELSE 0 END), 0) AS int) AS DefectCount,
               CAST(ISNULL(SUM(CASE WHEN i.Split = 'test' THEN 1 ELSE 0 END), 0) AS int) AS TestCount,
               CAST(COUNT(a.ImageId) AS int) AS AnnotatedCount
        FROM dbo.Images AS i
        LEFT JOIN dbo.Annotations AS a ON a.ImageId = i.ImageId
        WHERE i.ProjectId = p.ProjectId
    ) AS c
    WHERE @WithArchived = 1 OR p.IsArchived = 0
    ORDER BY p.Name;
END;
GO

CREATE PROCEDURE app.usp_Projects_SetThresholds
    @SessionToken           binary(32),
    @ProjectId              int,
    @MinOkImages            int,
    @MinImagesPerDefectType int,
    @TargetAccuracyPermille smallint
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    -- Never inside a caller's transaction (see the header of 002).
    SET IMPLICIT_TRANSACTIONS OFF;
    IF @@TRANCOUNT > 0
        THROW 50002, N'This procedure cannot be called inside a transaction.', 1;

    -- Parameters -> locals. No statement below uses a parameter.
    DECLARE @TokenHash binary(32) = CAST(HASHBYTES('SHA2_256', @SessionToken) AS binary(32));
    DECLARE @TargetId int = @ProjectId;
    DECLARE @NewMinOk int = @MinOkImages;
    DECLARE @NewMinPerType int = @MinImagesPerDefectType;
    DECLARE @NewTarget smallint = @TargetAccuracyPermille;

    DECLARE @Now datetime2(3) = SYSUTCDATETIME();

    DECLARE @ActorId int, @ActorKey varchar(50);
    EXEC internal.usp_Session_RequireAdmin @TokenHash, @Now, @ActorId OUTPUT, @ActorKey OUTPUT;

    IF @ActorId IS NULL
    BEGIN
        SELECT CAST(1 AS tinyint) AS Status;
        RETURN;
    END;

    IF @TargetId IS NULL
       OR @NewMinOk IS NULL OR @NewMinOk NOT BETWEEN 10 AND 100000
       OR @NewMinPerType IS NULL OR @NewMinPerType NOT BETWEEN 5 AND 100000
       OR @NewTarget IS NULL OR @NewTarget NOT BETWEEN 900 AND 999
    BEGIN
        SELECT CAST(2 AS tinyint) AS Status;
        RETURN;
    END;

    DECLARE @Status tinyint, @StillAdmin bit = 0, @Found bit = 0, @Archived bit,
            @CurMinOk int, @CurMinPerType int, @CurTarget smallint;

    BEGIN TRY
        BEGIN TRANSACTION;

        -- Lock order (header of 003): the project row first. The thresholds are part of the
        -- dataset stamp, so this serializes with usp_DatasetEvaluations_Save as well.
        SELECT @Found = 1, @Archived = IsArchived, @CurMinOk = MinOkImages,
               @CurMinPerType = MinImagesPerDefectType, @CurTarget = TargetAccuracyPermille
        FROM dbo.Projects WITH (UPDLOCK, HOLDLOCK)
        WHERE ProjectId = @TargetId;

        SELECT @StillAdmin = 1
        FROM internal.tvf_ValidSession(@TokenHash, @Now)
        WHERE UserId = @ActorId AND Role = 'Admin';

        IF @StillAdmin = 0
            SET @Status = 1;
        ELSE IF @Found = 0
            SET @Status = 4;
        ELSE IF @Archived = 1
            SET @Status = 6;
        ELSE IF @CurMinOk = @NewMinOk AND @CurMinPerType = @NewMinPerType AND @CurTarget = @NewTarget
            SET @Status = 0;   -- already so: nothing is written
        ELSE
        BEGIN
            UPDATE dbo.Projects
            SET MinOkImages = @NewMinOk, MinImagesPerDefectType = @NewMinPerType,
                TargetAccuracyPermille = @NewTarget, UpdatedAt = @Now
            WHERE ProjectId = @TargetId;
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
   app: dataset evaluations (Admin only)
------------------------------------------------------------------------------------------ */

CREATE PROCEDURE app.usp_DatasetEvaluations_GetStamp
    @SessionToken binary(32),
    @ProjectId    int
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    -- Never inside a caller's transaction (see the header of 002).
    SET IMPLICIT_TRANSACTIONS OFF;
    IF @@TRANCOUNT > 0
        THROW 50002, N'This procedure cannot be called inside a transaction.', 1;

    -- Parameters -> locals. No statement below uses a parameter.
    DECLARE @TokenHash binary(32) = CAST(HASHBYTES('SHA2_256', @SessionToken) AS binary(32));
    DECLARE @TargetId int = @ProjectId;

    DECLARE @Now datetime2(3) = SYSUTCDATETIME();

    DECLARE @ActorId int, @ActorKey varchar(50);
    EXEC internal.usp_Session_RequireAdmin @TokenHash, @Now, @ActorId OUTPUT, @ActorKey OUTPUT;

    IF @ActorId IS NULL
    BEGIN
        SELECT CAST(1 AS tinyint) AS Status, CAST(NULL AS binary(32)) AS DatasetStamp;
        RETURN;
    END;

    IF @TargetId IS NULL
    BEGIN
        SELECT CAST(2 AS tinyint) AS Status, CAST(NULL AS binary(32)) AS DatasetStamp;
        RETURN;
    END;

    DECLARE @Found bit = 0, @Stamp binary(32) = NULL;

    BEGIN TRY
        BEGIN TRANSACTION;

        -- The project row first (header): no change of this project is in progress while the
        -- stamp is computed, so it describes one committed state. An archived project has a stamp too.
        SELECT @Found = 1 FROM dbo.Projects WITH (UPDLOCK, HOLDLOCK) WHERE ProjectId = @TargetId;

        IF @Found = 1
            SET @Stamp = internal.ufn_DatasetStamp(@TargetId);

        COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH;

    IF @Found = 0
        SELECT CAST(4 AS tinyint) AS Status, CAST(NULL AS binary(32)) AS DatasetStamp;
    ELSE
        SELECT CAST(0 AS tinyint) AS Status, @Stamp AS DatasetStamp;
END;
GO

CREATE PROCEDURE app.usp_DatasetEvaluations_Save
    @SessionToken  binary(32),
    @ProjectId     int,
    @DatasetStamp  binary(32),
    @Score         tinyint,
    @Verdict       varchar(7),      -- each text parameter is one longer than its column (header of 003)
    @ErrorCount    int,
    @WarningCount  int,
    @DurationMs    int,
    @EngineVersion varchar(21),
    @Report        nvarchar(max)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    -- Never inside a caller's transaction (see the header of 002).
    SET IMPLICIT_TRANSACTIONS OFF;
    IF @@TRANCOUNT > 0
        THROW 50002, N'This procedure cannot be called inside a transaction.', 1;

    -- Parameters -> locals. No statement below uses a parameter.
    DECLARE @TokenHash binary(32) = CAST(HASHBYTES('SHA2_256', @SessionToken) AS binary(32));
    DECLARE @TargetId int = @ProjectId;
    DECLARE @ClientStamp binary(32) = @DatasetStamp;
    DECLARE @NewScore tinyint = @Score;
    DECLARE @NewVerdict varchar(7) = @Verdict;
    DECLARE @NewErrors int = @ErrorCount;
    DECLARE @NewWarnings int = @WarningCount;
    DECLARE @NewDuration int = @DurationMs;
    DECLARE @NewEngine varchar(21) = @EngineVersion;
    DECLARE @NewReport nvarchar(max) = @Report;

    DECLARE @Now datetime2(3) = SYSUTCDATETIME();

    DECLARE @ActorId int, @ActorKey varchar(50);
    EXEC internal.usp_Session_RequireAdmin @TokenHash, @Now, @ActorId OUTPUT, @ActorKey OUTPUT;

    IF @ActorId IS NULL
    BEGIN
        SELECT CAST(1 AS tinyint) AS Status, CAST(NULL AS bigint) AS EvaluationId;
        RETURN;
    END;

    -- Exact values only: binary comparison, and DATALENGTH = LEN rejects trailing spaces.
    DECLARE @Verdict6 varchar(6) = CASE
        WHEN DATALENGTH(@NewVerdict) <> LEN(@NewVerdict) THEN NULL
        WHEN @NewVerdict COLLATE Latin1_General_100_BIN2 = 'red' THEN 'red'
        WHEN @NewVerdict COLLATE Latin1_General_100_BIN2 = 'yellow' THEN 'yellow'
        WHEN @NewVerdict COLLATE Latin1_General_100_BIN2 = 'green' THEN 'green'
        ELSE NULL END;

    IF @TargetId IS NULL
       OR @ClientStamp IS NULL
       OR @NewScore IS NULL OR @NewScore > 100
       OR @Verdict6 IS NULL
       OR @NewErrors IS NULL OR @NewErrors < 0
       OR @NewWarnings IS NULL OR @NewWarnings < 0
       OR @NewDuration IS NULL OR @NewDuration < 0
       -- The verdict follows from the counts, and the score respects its cap.
       OR NOT ((@Verdict6 = 'red' AND @NewErrors > 0 AND @NewScore <= 49)
               OR (@Verdict6 = 'yellow' AND @NewErrors = 0 AND @NewWarnings > 0 AND @NewScore <= 89)
               OR (@Verdict6 = 'green' AND @NewErrors = 0 AND @NewWarnings = 0))
       OR @NewEngine IS NULL OR DATALENGTH(@NewEngine) NOT BETWEEN 1 AND 20
       OR @NewEngine COLLATE Latin1_General_100_BIN2 LIKE '%[^0-9A-Za-z.+_-]%'
       -- DATALENGTH first: ISJSON is not run on an oversized text.
       OR @NewReport IS NULL OR DATALENGTH(@NewReport) > 524288 OR ISJSON(@NewReport) <> 1
    BEGIN
        SELECT CAST(2 AS tinyint) AS Status, CAST(NULL AS bigint) AS EvaluationId;
        RETURN;
    END;

    DECLARE @Status tinyint, @StillAdmin bit = 0, @Found bit = 0, @Archived bit, @MinOk int, @MinPerType int,
            @CurrentStamp binary(32), @Images int, @Ok int, @Defect int, @Test int,
            @OkTest int, @DefectTest int, @Annotated int, @ActiveTypes int,
            @EvaluationId bigint = NULL;

    BEGIN TRY
        BEGIN TRANSACTION;

        -- Lock order (header): the project row first, held to the end. Every procedure that
        -- changes the dataset takes this lock first, so from here to COMMIT the dataset cannot
        -- change: the stamp compared below is the stamp of the state the evaluation is stored for.
        SELECT @Found = 1, @Archived = IsArchived, @MinOk = MinOkImages, @MinPerType = MinImagesPerDefectType
        FROM dbo.Projects WITH (UPDLOCK, HOLDLOCK)
        WHERE ProjectId = @TargetId;

        SELECT @StillAdmin = 1
        FROM internal.tvf_ValidSession(@TokenHash, @Now)
        WHERE UserId = @ActorId AND Role = 'Admin';

        IF @StillAdmin = 0
            SET @Status = 1;
        ELSE IF @Found = 0
            SET @Status = 4;
        ELSE IF @Archived = 1
            SET @Status = 6;
        ELSE
        BEGIN
            SET @CurrentStamp = internal.ufn_DatasetStamp(@TargetId);

            SELECT @Images = CAST(COUNT(*) AS int),
                   @Ok = CAST(ISNULL(SUM(CASE WHEN i.Label = 'ok' THEN 1 ELSE 0 END), 0) AS int),
                   @Defect = CAST(ISNULL(SUM(CASE WHEN i.Label = 'defect' THEN 1 ELSE 0 END), 0) AS int),
                   @Test = CAST(ISNULL(SUM(CASE WHEN i.Split = 'test' THEN 1 ELSE 0 END), 0) AS int),
                   @OkTest = CAST(ISNULL(SUM(CASE WHEN i.Label = 'ok' AND i.Split = 'test' THEN 1 ELSE 0 END), 0) AS int),
                   @DefectTest = CAST(ISNULL(SUM(CASE WHEN i.Label = 'defect' AND i.Split = 'test' THEN 1 ELSE 0 END), 0) AS int),
                   @Annotated = CAST(COUNT(a.ImageId) AS int)
            FROM dbo.Images AS i
            LEFT JOIN dbo.Annotations AS a ON a.ImageId = i.ImageId
            WHERE i.ProjectId = @TargetId;

            SELECT @ActiveTypes = CAST(COUNT(*) AS int)
            FROM dbo.DefectTypes
            WHERE ProjectId = @TargetId AND IsActive = 1;

            -- 5: the dataset changed during the evaluation, or the verdict would allow training
            -- although the database itself sees that the dataset cannot satisfy the contract's
            -- errors (see the header): too few OK images, no active defect type, fewer marked
            -- pictures in total than one active type needs, or an OK / defect part with nothing
            -- in test.
            IF @CurrentStamp IS NULL OR @CurrentStamp <> @ClientStamp
               OR (@Verdict6 <> 'red'
                   AND (@Ok < @MinOk
                        OR @ActiveTypes = 0
                        OR @Annotated < @MinPerType
                        OR (@Ok > 0 AND @OkTest = 0)
                        OR (@Defect > 0 AND @DefectTest = 0)))
                SET @Status = 5;
            ELSE
            BEGIN
                INSERT INTO dbo.DatasetEvaluations (ProjectId, DatasetStamp, Score, Verdict, ErrorCount, WarningCount,
                                                    ImageCount, OkCount, DefectCount, TestCount, DurationMs,
                                                    EngineVersion, Report, CreatedByUserId, CreatedAt)
                VALUES (@TargetId, @CurrentStamp, @NewScore, @Verdict6, @NewErrors, @NewWarnings,
                        @Images, @Ok, @Defect, @Test, @NewDuration,
                        @NewEngine, @NewReport, @ActorId, @Now);
                SET @EvaluationId = CAST(SCOPE_IDENTITY() AS bigint);

                -- Retention: the newest 50 evaluations of the project are kept.
                DELETE e
                FROM dbo.DatasetEvaluations AS e
                WHERE e.ProjectId = @TargetId
                  AND e.EvaluationId < (SELECT MIN(k.EvaluationId)
                                        FROM (SELECT TOP (50) EvaluationId
                                              FROM dbo.DatasetEvaluations
                                              WHERE ProjectId = @TargetId
                                              ORDER BY EvaluationId DESC) AS k);
                SET @Status = 0;
            END;
        END;

        COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH;

    SELECT @Status AS Status, @EvaluationId AS EvaluationId;
END;
GO

CREATE PROCEDURE app.usp_DatasetEvaluations_List
    @SessionToken binary(32),
    @ProjectId    int
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    -- Never inside a caller's transaction (see the header of 002).
    SET IMPLICIT_TRANSACTIONS OFF;
    IF @@TRANCOUNT > 0
        THROW 50002, N'This procedure cannot be called inside a transaction.', 1;

    -- Parameters -> locals. No statement below uses a parameter.
    DECLARE @TokenHash binary(32) = CAST(HASHBYTES('SHA2_256', @SessionToken) AS binary(32));
    DECLARE @TargetId int = @ProjectId;

    DECLARE @Now datetime2(3) = SYSUTCDATETIME();

    DECLARE @ActorId int, @ActorKey varchar(50);
    EXEC internal.usp_Session_RequireAdmin @TokenHash, @Now, @ActorId OUTPUT, @ActorKey OUTPUT;

    IF @ActorId IS NULL
    BEGIN
        SELECT CAST(1 AS tinyint) AS Status;
        RETURN;
    END;

    IF @TargetId IS NULL
    BEGIN
        SELECT CAST(2 AS tinyint) AS Status;
        RETURN;
    END;

    DECLARE @Found bit = 0, @Stamp binary(32) = NULL;

    BEGIN TRY
        BEGIN TRANSACTION;

        -- The current stamp, once, under the project lock (see usp_DatasetEvaluations_GetStamp).
        -- An archived project can still be read.
        SELECT @Found = 1 FROM dbo.Projects WITH (UPDLOCK, HOLDLOCK) WHERE ProjectId = @TargetId;

        IF @Found = 1
            SET @Stamp = internal.ufn_DatasetStamp(@TargetId);

        COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH;

    IF @Found = 0
    BEGIN
        SELECT CAST(4 AS tinyint) AS Status;
        RETURN;
    END;

    SELECT CAST(0 AS tinyint) AS Status;

    SELECT TOP (50)
           e.EvaluationId, e.CreatedAt, u.Username AS CreatedBy, e.Score, e.Verdict,
           e.ErrorCount, e.WarningCount, e.ImageCount, e.OkCount, e.DefectCount, e.TestCount, e.DurationMs,
           CAST(CASE WHEN e.DatasetStamp = @Stamp THEN 1 ELSE 0 END AS bit) AS IsCurrent
    FROM dbo.DatasetEvaluations AS e
    JOIN dbo.Users AS u ON u.UserId = e.CreatedByUserId
    WHERE e.ProjectId = @TargetId
    ORDER BY e.EvaluationId DESC;
END;
GO

CREATE PROCEDURE app.usp_DatasetEvaluations_Get
    @SessionToken binary(32),
    @EvaluationId bigint
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    -- Never inside a caller's transaction (see the header of 002).
    SET IMPLICIT_TRANSACTIONS OFF;
    IF @@TRANCOUNT > 0
        THROW 50002, N'This procedure cannot be called inside a transaction.', 1;

    -- Parameters -> locals. No statement below uses a parameter.
    DECLARE @TokenHash binary(32) = CAST(HASHBYTES('SHA2_256', @SessionToken) AS binary(32));
    DECLARE @TargetEvaluationId bigint = @EvaluationId;

    DECLARE @Now datetime2(3) = SYSUTCDATETIME();

    DECLARE @ActorId int, @ActorKey varchar(50);
    EXEC internal.usp_Session_RequireAdmin @TokenHash, @Now, @ActorId OUTPUT, @ActorKey OUTPUT;

    IF @ActorId IS NULL
    BEGIN
        SELECT CAST(1 AS tinyint) AS Status;
        RETURN;
    END;

    IF @TargetEvaluationId IS NULL
    BEGIN
        SELECT CAST(2 AS tinyint) AS Status;
        RETURN;
    END;

    -- The project of the evaluation, without a lock (it never changes): the project row is locked first.
    DECLARE @TargetId int;
    SELECT @TargetId = ProjectId FROM dbo.DatasetEvaluations WHERE EvaluationId = @TargetEvaluationId;

    IF @TargetId IS NULL
    BEGIN
        SELECT CAST(4 AS tinyint) AS Status;
        RETURN;
    END;

    DECLARE @Stamp binary(32) = NULL;

    BEGIN TRY
        BEGIN TRANSACTION;

        SELECT @Stamp = internal.ufn_DatasetStamp(ProjectId)
        FROM dbo.Projects WITH (UPDLOCK, HOLDLOCK)
        WHERE ProjectId = @TargetId;

        COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH;

    -- Read once into a table variable: the evaluation may be removed by retention at any moment,
    -- and the status must describe the row that is returned.
    DECLARE @Row TABLE (
        EvaluationId bigint NOT NULL, CreatedAt datetime2(3) NOT NULL, CreatedBy nvarchar(50) NOT NULL,
        Score tinyint NOT NULL, Verdict varchar(6) COLLATE Latin1_General_100_BIN2 NOT NULL,
        ErrorCount int NOT NULL, WarningCount int NOT NULL, ImageCount int NOT NULL, OkCount int NOT NULL,
        DefectCount int NOT NULL, TestCount int NOT NULL, DurationMs int NOT NULL, IsCurrent bit NOT NULL,
        ProjectId int NOT NULL, EngineVersion varchar(20) COLLATE Latin1_General_100_BIN2 NOT NULL, Report nvarchar(max) NOT NULL);

    INSERT INTO @Row
    SELECT e.EvaluationId, e.CreatedAt, u.Username, e.Score, e.Verdict,
           e.ErrorCount, e.WarningCount, e.ImageCount, e.OkCount, e.DefectCount, e.TestCount, e.DurationMs,
           CAST(CASE WHEN e.DatasetStamp = @Stamp THEN 1 ELSE 0 END AS bit),
           e.ProjectId, e.EngineVersion, e.Report
    FROM dbo.DatasetEvaluations AS e
    JOIN dbo.Users AS u ON u.UserId = e.CreatedByUserId
    WHERE e.EvaluationId = @TargetEvaluationId;

    IF NOT EXISTS (SELECT 1 FROM @Row)
    BEGIN
        SELECT CAST(4 AS tinyint) AS Status;
        RETURN;
    END;

    SELECT CAST(0 AS tinyint) AS Status;

    SELECT EvaluationId, CreatedAt, CreatedBy, Score, Verdict, ErrorCount, WarningCount, ImageCount, OkCount,
           DefectCount, TestCount, DurationMs, IsCurrent, ProjectId, EngineVersion, Report
    FROM @Row;
END;
GO

-- No new grants: GRANT EXECUTE ON SCHEMA::app TO licenta_app (001) covers the procedures above;
-- dbo.DatasetEvaluations and internal.ufn_DatasetStamp are reached only through ownership chaining.

INSERT INTO dbo.SchemaVersion (Version, Description) VALUES (4, N'Dataset evaluation: thresholds, dataset stamp, evaluation reports');
GO
