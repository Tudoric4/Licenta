/*
    Migration 005 - initial training: the training runs and the stored models.
    Contract: docs/antrenare.md, section "Baza de date (migrarea 005)". Target: SQL Server 2019+
    (Express). Requires migration 004.

    Runs in the current database. Batches are separated by GO on its own line; the runner
    (db/setup.ps1, test fixtures) executes all batches on one connection inside one
    transaction, so this file contains no BEGIN TRAN / COMMIT of its own. It applies on top of a
    database at version 4 that already holds data: there are no training runs or models yet.

    Security model: unchanged from 001-004 (see their headers).
    - Every procedure requires a valid session with the Admin role (internal.usp_Session_RequireAdmin,
      from the session token); write procedures check again, inside their transaction and under
      their locks, that the caller is still an active Admin with a valid session.
    - dbo.TrainingRuns and dbo.Models get no grant: licenta_app (EXECUTE on schema app only)
      reaches them only through ownership chaining. The new procedures are in schema app, covered
      by the existing GRANT EXECUTE ON SCHEMA::app TO licenta_app.
    - No dynamic SQL. No OPTION (RECOMPILE). Parameters are copied into locals in the first
      DECLAREs (the session token only as its SHA2_256 hash); no statement uses a parameter.
    - No procedure runs inside a caller's transaction (THROW 50002), as in 002.
    - Both tables are written only by an Admin session, and their growth is bounded:
      dbo.TrainingRuns keeps the newest 50 runs of each project (plus the runs that still have a
      model, at most 5), deleted by usp_TrainingRuns_Start, the only procedure that adds a run;
      dbo.Models keeps per project the champion, the challenger and the newest 3 archived models,
      deleted by the procedure that archived one too many.

    The training gate is enforced here, not only in the application. usp_TrainingRuns_Start, under
    the update lock on the project's row (the lock every dataset-changing procedure takes first),
    computes the current dataset stamp and refuses (5) unless the client's stamp is that stamp, the
    project's newest evaluation (highest EvaluationId) has that stamp too, and its verdict is not
    red. The image counts of a run are counted here, never received, and a model's confusion
    matrix must add up to the test counts of its run: in the procedure (2) and in constraints.
    The composite foreign key FK_Models_TrainingRuns also ties a model's project, key, dataset
    stamp and test counts to those of its run, whoever writes the row. The database cannot check
    that the predictions were made honestly: they come from the ML server through an Admin's client.

    At most one running run and at most one champion and one challenger per project: filtered
    unique indexes, so that no writer, through the procedures or around them, can create a second.

    Versions are never reused: a new model gets the highest Version of its project + 1. The model
    with the highest Version is never deleted (it is the champion, the challenger or the newest
    archived model, and pruning keeps the newest 3 archived), so the highest Version only grows.

    Lock order: the rule of 003 holds. Every procedure here that writes, and every one that
    computes the dataset stamp, first takes the update lock (UPDLOCK, HOLDLOCK) on the project's
    row in dbo.Projects, and only then reads or writes rows of dbo.TrainingRuns, dbo.Models,
    dbo.DatasetEvaluations or the dataset tables. Procedures that start from a run or a model read
    its ProjectId first without a lock (it never changes), then lock the project row and read the
    run or model again under the lock. All writes of one project's runs and models are therefore
    serialized on that row. A ModelKey is unique across projects: usp_TrainingRuns_Start also takes
    UPDLOCK, HOLDLOCK on its key range in dbo.TrainingRuns, after the project row, so two starts
    with the same key are serialized there and the loser gets status 2, never a unique-key error.
    (dbo.Models needs no such check: a model's key is the key of its run, which exists as long as
    the model does.) That key range can reach a row of another project: two starts in projects
    that are both deleting old runs can, rarely, wait on each other; the repository retries a
    deadlock victim once.

    Apart from that key range, a transaction locks only rows of its own project. Every statement
    inside a transaction that finds rows by ProjectId carries FORCESEEK:
    on small tables the optimizer would otherwise scan the whole table and stop at rows another
    project's transaction holds locked, which, together with a lock that project is waiting for,
    is a deadlock between two projects. The two list procedures read outside any transaction and
    carry no hint: a reader that holds no lock cannot close a circle, while a forced seek with
    key lookups could (index row held, table row wanted, against a delete that holds them the
    other way round).
*/

IF OBJECT_ID(N'dbo.SchemaVersion', N'U') IS NULL
    THROW 50000, N'Migration 005 requires migration 004, which has not been applied to this database.', 1;
IF NOT EXISTS (SELECT 1 FROM dbo.SchemaVersion WHERE Version = 4)
    THROW 50000, N'Migration 005 requires migration 004, which has not been applied to this database.', 1;
IF EXISTS (SELECT 1 FROM dbo.SchemaVersion WHERE Version >= 5)
    THROW 50000, N'Migration 005 has already been applied to this database.', 1;
GO

/* ------------------------------------------------------------------------------------------
   Tables
------------------------------------------------------------------------------------------ */

CREATE TABLE dbo.TrainingRuns
(
    TrainingRunId          bigint           NOT NULL IDENTITY(1, 1) CONSTRAINT PK_TrainingRuns PRIMARY KEY,
    ProjectId              int              NOT NULL CONSTRAINT FK_TrainingRuns_Projects REFERENCES dbo.Projects (ProjectId),
    -- DATALENGTH = LEN rejects trailing spaces, which '=' and IN ignore.
    State                  varchar(9)       COLLATE Latin1_General_100_BIN2 NOT NULL
                                            CONSTRAINT CK_TrainingRuns_State CHECK (
                                                State IN ('running', 'succeeded', 'failed', 'cancelled', 'abandoned')
                                                AND DATALENGTH(State) = LEN(State)),
    -- The output folder, chosen by the application.
    ModelKey               uniqueidentifier NOT NULL
                                            CONSTRAINT CK_TrainingRuns_ModelKey CHECK (ModelKey <> '00000000-0000-0000-0000-000000000000'),
    -- The dataset state the run was started on (internal.ufn_DatasetStamp under the project lock).
    DatasetStamp           binary(32)       NOT NULL,
    -- The evaluation that opened the gate. No foreign key: old evaluations are deleted (004).
    EvaluationId           bigint           NOT NULL CONSTRAINT CK_TrainingRuns_EvaluationId CHECK (EvaluationId > 0),
    EvaluationVerdict      varchar(6)       COLLATE Latin1_General_100_BIN2 NOT NULL
                                            CONSTRAINT CK_TrainingRuns_EvaluationVerdict CHECK (
                                                EvaluationVerdict IN ('yellow', 'green')
                                                AND DATALENGTH(EvaluationVerdict) = LEN(EvaluationVerdict)),
    -- The warning recorded when a run starts on a yellow evaluation (0 on green).
    EvaluationWarningCount int              NOT NULL CONSTRAINT CK_TrainingRuns_EvaluationWarningCount CHECK (EvaluationWarningCount >= 0),
    Seed                   int              NOT NULL CONSTRAINT CK_TrainingRuns_Seed CHECK (Seed >= 0),
    MaxMissRatePermille    smallint         NOT NULL CONSTRAINT CK_TrainingRuns_MaxMissRatePermille CHECK (MaxMissRatePermille BETWEEN 0 AND 200),
    -- Counted by the database at start, under the project lock; never received from the client.
    TrainOkCount           int              NOT NULL CONSTRAINT CK_TrainingRuns_TrainOkCount CHECK (TrainOkCount >= 0),
    TrainDefectCount       int              NOT NULL CONSTRAINT CK_TrainingRuns_TrainDefectCount CHECK (TrainDefectCount >= 0),
    TestOkCount            int              NOT NULL CONSTRAINT CK_TrainingRuns_TestOkCount CHECK (TestOkCount >= 0),
    TestDefectCount        int              NOT NULL CONSTRAINT CK_TrainingRuns_TestDefectCount CHECK (TestDefectCount >= 0),
    StartedByUserId        int              NOT NULL CONSTRAINT FK_TrainingRuns_StartedBy REFERENCES dbo.Users (UserId),
    StartedAt              datetime2(3)     NOT NULL,
    FinishedAt             datetime2(3)     NULL,
    DurationMs             int              NULL CONSTRAINT CK_TrainingRuns_DurationMs CHECK (DurationMs >= 0),
    -- A stable code: 1-40 characters among lower-case ASCII letters, digits and '_'. No free text.
    ErrorCode              varchar(40)      COLLATE Latin1_General_100_BIN2 NULL
                                            CONSTRAINT CK_TrainingRuns_ErrorCodeFormat CHECK (
                                                DATALENGTH(ErrorCode) BETWEEN 1 AND 40
                                                AND ErrorCode NOT LIKE '%[^a-z0-9_]%'),
    -- The licenta_ml version: same rule as dbo.DatasetEvaluations.EngineVersion.
    EngineVersion          varchar(20)      COLLATE Latin1_General_100_BIN2 NULL
                                            CONSTRAINT CK_TrainingRuns_EngineVersionFormat CHECK (
                                                DATALENGTH(EngineVersion) BETWEEN 1 AND 20
                                                AND EngineVersion NOT LIKE '%[^0-9A-Za-z.+_-]%'),
    CONSTRAINT UQ_TrainingRuns_ModelKey UNIQUE (ModelKey),
    -- The target of FK_Models_TrainingRuns: a model carries these values of its run.
    CONSTRAINT UQ_TrainingRuns_ModelLink UNIQUE (TrainingRunId, ProjectId, ModelKey, DatasetStamp, TestOkCount, TestDefectCount),
    -- FinishedAt is NULL exactly while the run is running.
    CONSTRAINT CK_TrainingRuns_Finished CHECK (
        (State = 'running' AND FinishedAt IS NULL) OR (State <> 'running' AND FinishedAt IS NOT NULL)),
    -- A duration is known for a run that was closed by its application, never for one that was
    -- abandoned or is still running.
    CONSTRAINT CK_TrainingRuns_Duration CHECK (
        (State IN ('running', 'abandoned') AND DurationMs IS NULL)
        OR (State IN ('succeeded', 'failed', 'cancelled') AND DurationMs IS NOT NULL)),
    -- An error code exactly for a failed run.
    CONSTRAINT CK_TrainingRuns_ErrorCode CHECK (
        (State = 'failed' AND ErrorCode IS NOT NULL) OR (State <> 'failed' AND ErrorCode IS NULL)),
    -- The engine version exactly for a succeeded run.
    CONSTRAINT CK_TrainingRuns_EngineVersion CHECK (
        (State = 'succeeded' AND EngineVersion IS NOT NULL) OR (State <> 'succeeded' AND EngineVersion IS NULL))
);
GO
-- The history of a project, newest first: one seek; also the retention delete.
CREATE INDEX IX_TrainingRuns_Project ON dbo.TrainingRuns (ProjectId, TrainingRunId DESC);
GO
-- At most one running run per project.
CREATE UNIQUE INDEX UQ_TrainingRuns_Running ON dbo.TrainingRuns (ProjectId) WHERE State = 'running';
GO

CREATE TABLE dbo.Models
(
    ModelId         bigint           NOT NULL IDENTITY(1, 1) CONSTRAINT PK_Models PRIMARY KEY,
    ProjectId       int              NOT NULL CONSTRAINT FK_Models_Projects REFERENCES dbo.Projects (ProjectId),
    Version         int              NOT NULL CONSTRAINT CK_Models_Version CHECK (Version >= 1),
    State           varchar(10)      COLLATE Latin1_General_100_BIN2 NOT NULL
                                     CONSTRAINT CK_Models_State CHECK (
                                         State IN ('champion', 'challenger', 'archived')
                                         AND DATALENGTH(State) = LEN(State)),
    -- The model's folder: the output folder of its run.
    ModelKey        uniqueidentifier NOT NULL
                                     CONSTRAINT CK_Models_ModelKey CHECK (ModelKey <> '00000000-0000-0000-0000-000000000000'),
    TrainingRunId   bigint           NOT NULL,
    -- The dataset state the model was trained and measured on: the stamp of its run.
    DatasetStamp    binary(32)       NOT NULL,
    -- Copied from the run (counted by the database). Positive = DEFECT.
    TestOkCount     int              NOT NULL CONSTRAINT CK_Models_TestOkCount CHECK (TestOkCount >= 0),
    TestDefectCount int              NOT NULL CONSTRAINT CK_Models_TestDefectCount CHECK (TestDefectCount >= 0),
    TruePositives   int              NOT NULL CONSTRAINT CK_Models_TruePositives CHECK (TruePositives >= 0),
    FalseNegatives  int              NOT NULL CONSTRAINT CK_Models_FalseNegatives CHECK (FalseNegatives >= 0),
    FalsePositives  int              NOT NULL CONSTRAINT CK_Models_FalsePositives CHECK (FalsePositives >= 0),
    TrueNegatives   int              NOT NULL CONSTRAINT CK_Models_TrueNegatives CHECK (TrueNegatives >= 0),
    -- Image AUROC on the test set x 10000; NULL when it could not be measured.
    AurocPermyriad  smallint         NULL CONSTRAINT CK_Models_AurocPermyriad CHECK (AurocPermyriad BETWEEN 0 AND 10000),
    PatchcoreSha256 binary(32)       NOT NULL,
    SegformerSha256 binary(32)       NOT NULL,
    UnetppSha256    binary(32)       NOT NULL,
    MetaSha256      binary(32)       NOT NULL,
    -- Each file is 1 byte to 2 GiB.
    PatchcoreSize   bigint           NOT NULL CONSTRAINT CK_Models_PatchcoreSize CHECK (PatchcoreSize BETWEEN 1 AND 2147483648),
    SegformerSize   bigint           NOT NULL CONSTRAINT CK_Models_SegformerSize CHECK (SegformerSize BETWEEN 1 AND 2147483648),
    UnetppSize      bigint           NOT NULL CONSTRAINT CK_Models_UnetppSize CHECK (UnetppSize BETWEEN 1 AND 2147483648),
    MetaSize        bigint           NOT NULL CONSTRAINT CK_Models_MetaSize CHECK (MetaSize BETWEEN 1 AND 2147483648),
    EngineVersion   varchar(20)      COLLATE Latin1_General_100_BIN2 NOT NULL
                                     CONSTRAINT CK_Models_EngineVersion CHECK (
                                         DATALENGTH(EngineVersion) BETWEEN 1 AND 20
                                         AND EngineVersion NOT LIKE '%[^0-9A-Za-z.+_-]%'),
    -- JSON, at most 262144 UTF-16 code units (the unit of .NET string.Length).
    Report          nvarchar(max)    NOT NULL
                                     CONSTRAINT CK_Models_Report CHECK (DATALENGTH(Report) <= 524288 AND ISJSON(Report) = 1),
    CreatedByUserId int              NOT NULL CONSTRAINT FK_Models_CreatedBy REFERENCES dbo.Users (UserId),
    CreatedAt       datetime2(3)     NOT NULL,
    UpdatedAt       datetime2(3)     NOT NULL,
    CONSTRAINT UQ_Models_ModelKey UNIQUE (ModelKey),
    CONSTRAINT UQ_Models_TrainingRun UNIQUE (TrainingRunId),
    CONSTRAINT UQ_Models_Project_Version UNIQUE (ProjectId, Version),
    -- The run of the model, with the same project, key, stamp and test counts.
    CONSTRAINT FK_Models_TrainingRuns FOREIGN KEY (TrainingRunId, ProjectId, ModelKey, DatasetStamp, TestOkCount, TestDefectCount)
        REFERENCES dbo.TrainingRuns (TrainingRunId, ProjectId, ModelKey, DatasetStamp, TestOkCount, TestDefectCount),
    -- The confusion matrix covers the test set exactly. bigint: no overflow.
    CONSTRAINT CK_Models_Confusion CHECK (
        CAST(TruePositives AS bigint) + FalseNegatives = TestDefectCount
        AND CAST(FalsePositives AS bigint) + TrueNegatives = TestOkCount)
);
GO
-- At most one champion and at most one challenger per project.
CREATE UNIQUE INDEX UQ_Models_Champion ON dbo.Models (ProjectId) WHERE State = 'champion';
GO
CREATE UNIQUE INDEX UQ_Models_Challenger ON dbo.Models (ProjectId) WHERE State = 'challenger';
GO

/* ------------------------------------------------------------------------------------------
   app: training runs (Admin only)
   Check order (docs/antrenare.md): authorization (1), input (2), existence (4), archived (6),
   then conflict (5).
------------------------------------------------------------------------------------------ */

CREATE PROCEDURE app.usp_TrainingRuns_Start
    @SessionToken        binary(32),
    @ProjectId           int,
    @DatasetStamp        binary(32),
    @ModelKey            uniqueidentifier,
    @Seed                int,
    @MaxMissRatePermille smallint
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
    DECLARE @NewKey uniqueidentifier = @ModelKey;
    DECLARE @NewSeed int = @Seed;
    DECLARE @NewMaxMiss smallint = @MaxMissRatePermille;

    DECLARE @Now datetime2(3) = SYSUTCDATETIME();

    DECLARE @ActorId int, @ActorKey varchar(50);
    EXEC internal.usp_Session_RequireAdmin @TokenHash, @Now, @ActorId OUTPUT, @ActorKey OUTPUT;

    IF @ActorId IS NULL
    BEGIN
        SELECT CAST(1 AS tinyint) AS Status, CAST(NULL AS bigint) AS TrainingRunId, CAST(NULL AS varchar(6)) AS EvaluationVerdict,
               CAST(NULL AS int) AS TrainOkCount, CAST(NULL AS int) AS TrainDefectCount,
               CAST(NULL AS int) AS TestOkCount, CAST(NULL AS int) AS TestDefectCount;
        RETURN;
    END;

    IF @TargetId IS NULL
       OR @ClientStamp IS NULL
       OR @NewKey IS NULL OR @NewKey = '00000000-0000-0000-0000-000000000000'
       OR @NewSeed IS NULL OR @NewSeed < 0
       OR @NewMaxMiss IS NULL OR @NewMaxMiss NOT BETWEEN 0 AND 200
    BEGIN
        SELECT CAST(2 AS tinyint) AS Status, CAST(NULL AS bigint) AS TrainingRunId, CAST(NULL AS varchar(6)) AS EvaluationVerdict,
               CAST(NULL AS int) AS TrainOkCount, CAST(NULL AS int) AS TrainDefectCount,
               CAST(NULL AS int) AS TestOkCount, CAST(NULL AS int) AS TestDefectCount;
        RETURN;
    END;

    DECLARE @Status tinyint, @StillAdmin bit = 0, @Found bit = 0, @Archived bit, @KeyUsed bit = 0,
            @CurrentStamp binary(32), @EvaluationId bigint = NULL, @EvaluationStamp binary(32),
            @EvaluationVerdict varchar(6) = NULL, @EvaluationWarnings int,
            @TrainOk int = NULL, @TrainDefect int = NULL, @TestOk int = NULL, @TestDefect int = NULL,
            @RunId bigint = NULL;
    DECLARE @Abandoned TABLE (ModelKey uniqueidentifier NOT NULL);

    BEGIN TRY
        BEGIN TRANSACTION;

        -- Lock order (header): the project row first, held to the end. Every procedure that
        -- changes the dataset or saves an evaluation takes this lock first, so from here to COMMIT
        -- neither the dataset nor the project's evaluations can change: the gate checked below
        -- is the gate of the state the run is recorded for.
        SELECT @Found = 1, @Archived = IsArchived
        FROM dbo.Projects WITH (UPDLOCK, HOLDLOCK)
        WHERE ProjectId = @TargetId;

        -- A ModelKey is unique across projects: its key range is locked too, after the project.
        -- (A model's key is always the key of an existing run: FK_Models_TrainingRuns.)
        SELECT @KeyUsed = 1 FROM dbo.TrainingRuns WITH (UPDLOCK, HOLDLOCK) WHERE ModelKey = @NewKey;

        SELECT @StillAdmin = 1
        FROM internal.tvf_ValidSession(@TokenHash, @Now)
        WHERE UserId = @ActorId AND Role = 'Admin';

        IF @StillAdmin = 0
            SET @Status = 1;
        ELSE IF @KeyUsed = 1
            SET @Status = 2;   -- the client generates random keys: a collision is not a normal case
        ELSE IF @Found = 0
            SET @Status = 4;
        ELSE IF @Archived = 1
            SET @Status = 6;
        ELSE
        BEGIN
            SET @CurrentStamp = internal.ufn_DatasetStamp(@TargetId);

            -- The newest evaluation of the project decides the gate.
            SELECT TOP (1) @EvaluationId = e.EvaluationId, @EvaluationStamp = e.DatasetStamp,
                           @EvaluationVerdict = e.Verdict, @EvaluationWarnings = e.WarningCount
            FROM dbo.DatasetEvaluations AS e
            WHERE e.ProjectId = @TargetId
            ORDER BY e.EvaluationId DESC;

            -- 5: the gate is closed (no evaluation, the newest one is outdated or red) or the
            -- dataset changed since the client read the stamp.
            IF @EvaluationId IS NULL
               OR @CurrentStamp IS NULL
               OR @EvaluationStamp <> @CurrentStamp
               OR @EvaluationVerdict NOT IN ('yellow', 'green')
               OR @ClientStamp <> @CurrentStamp
            BEGIN
                SET @Status = 5;
                SET @EvaluationVerdict = NULL;
            END
            ELSE
            BEGIN
                SELECT @TrainOk = CAST(ISNULL(SUM(CASE WHEN i.Label = 'ok' AND i.Split = 'train' THEN 1 ELSE 0 END), 0) AS int),
                       @TrainDefect = CAST(ISNULL(SUM(CASE WHEN i.Label = 'defect' AND i.Split = 'train' THEN 1 ELSE 0 END), 0) AS int),
                       @TestOk = CAST(ISNULL(SUM(CASE WHEN i.Label = 'ok' AND i.Split = 'test' THEN 1 ELSE 0 END), 0) AS int),
                       @TestDefect = CAST(ISNULL(SUM(CASE WHEN i.Label = 'defect' AND i.Split = 'test' THEN 1 ELSE 0 END), 0) AS int)
                FROM dbo.Images AS i
                WHERE i.ProjectId = @TargetId;

                -- A run left running belongs to an application that went away: it is closed, and
                -- its folder, which nothing owns any more, is returned for deletion.
                UPDATE r
                SET State = 'abandoned', FinishedAt = @Now
                OUTPUT inserted.ModelKey INTO @Abandoned (ModelKey)
                FROM dbo.TrainingRuns AS r WITH (FORCESEEK)
                WHERE r.ProjectId = @TargetId AND r.State = 'running';

                INSERT INTO dbo.TrainingRuns (ProjectId, State, ModelKey, DatasetStamp, EvaluationId, EvaluationVerdict,
                                              EvaluationWarningCount, Seed, MaxMissRatePermille,
                                              TrainOkCount, TrainDefectCount, TestOkCount, TestDefectCount,
                                              StartedByUserId, StartedAt)
                VALUES (@TargetId, 'running', @NewKey, @CurrentStamp, @EvaluationId, @EvaluationVerdict,
                        @EvaluationWarnings, @NewSeed, @NewMaxMiss,
                        @TrainOk, @TrainDefect, @TestOk, @TestDefect,
                        @ActorId, @Now);
                SET @RunId = CAST(SCOPE_IDENTITY() AS bigint);

                -- Retention: the newest 50 runs of the project are kept, and every run that still
                -- has a model (at most 5, see the pruning of dbo.Models).
                DELETE r
                FROM dbo.TrainingRuns AS r WITH (FORCESEEK)
                WHERE r.ProjectId = @TargetId
                  AND r.TrainingRunId < (SELECT MIN(k.TrainingRunId)
                                         FROM (SELECT TOP (50) t.TrainingRunId
                                               FROM dbo.TrainingRuns AS t WITH (FORCESEEK)
                                               WHERE t.ProjectId = @TargetId
                                               ORDER BY t.TrainingRunId DESC) AS k)
                  AND NOT EXISTS (SELECT 1 FROM dbo.Models AS m WITH (FORCESEEK) WHERE m.TrainingRunId = r.TrainingRunId);

                SET @Status = 0;
            END;
        END;

        COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH;

    IF @Status <> 0
    BEGIN
        SELECT @Status AS Status, CAST(NULL AS bigint) AS TrainingRunId, CAST(NULL AS varchar(6)) AS EvaluationVerdict,
               CAST(NULL AS int) AS TrainOkCount, CAST(NULL AS int) AS TrainDefectCount,
               CAST(NULL AS int) AS TestOkCount, CAST(NULL AS int) AS TestDefectCount;
        RETURN;
    END;

    SELECT @Status AS Status, @RunId AS TrainingRunId, @EvaluationVerdict AS EvaluationVerdict,
           @TrainOk AS TrainOkCount, @TrainDefect AS TrainDefectCount, @TestOk AS TestOkCount, @TestDefect AS TestDefectCount;

    SELECT ModelKey FROM @Abandoned;
END;
GO

CREATE PROCEDURE app.usp_TrainingRuns_Finish
    @SessionToken  binary(32),
    @TrainingRunId bigint,
    @State         varchar(10),     -- each text parameter is one longer than its column (header of 003)
    @ErrorCode     nvarchar(41),    -- nvarchar: a non-ASCII character reaches the check instead of a best-fit ASCII lookalike
    @DurationMs    int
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
    DECLARE @TargetRunId bigint = @TrainingRunId;
    DECLARE @NewState varchar(10) = @State;
    DECLARE @NewError nvarchar(41) = @ErrorCode;
    DECLARE @NewDuration int = @DurationMs;

    DECLARE @Now datetime2(3) = SYSUTCDATETIME();

    DECLARE @ActorId int, @ActorKey varchar(50);
    EXEC internal.usp_Session_RequireAdmin @TokenHash, @Now, @ActorId OUTPUT, @ActorKey OUTPUT;

    IF @ActorId IS NULL
    BEGIN
        SELECT CAST(1 AS tinyint) AS Status;
        RETURN;
    END;

    -- Exact values only: binary comparison, and DATALENGTH = LEN rejects trailing spaces.
    DECLARE @State9 varchar(9) = CASE
        WHEN DATALENGTH(@NewState) <> LEN(@NewState) THEN NULL
        WHEN @NewState COLLATE Latin1_General_100_BIN2 = 'failed' THEN 'failed'
        WHEN @NewState COLLATE Latin1_General_100_BIN2 = 'cancelled' THEN 'cancelled'
        ELSE NULL END;

    IF @TargetRunId IS NULL
       OR @State9 IS NULL
       -- An error code exactly for a failed run, of the stable form.
       OR (@State9 = 'failed' AND (@NewError IS NULL
                                   -- nvarchar: count characters; a space is refused by the pattern below
                                   OR LEN(@NewError) NOT BETWEEN 1 AND 40
                                   OR @NewError COLLATE Latin1_General_100_BIN2 LIKE '%[^a-z0-9_]%'))
       OR (@State9 = 'cancelled' AND @NewError IS NOT NULL)
       OR @NewDuration IS NULL OR @NewDuration < 0
    BEGIN
        SELECT CAST(2 AS tinyint) AS Status;
        RETURN;
    END;

    -- The project of the run, without a lock (it never changes): the project row is locked first.
    DECLARE @TargetId int;
    SELECT @TargetId = ProjectId FROM dbo.TrainingRuns WHERE TrainingRunId = @TargetRunId;

    IF @TargetId IS NULL
    BEGIN
        SELECT CAST(4 AS tinyint) AS Status;
        RETURN;
    END;

    DECLARE @Status tinyint, @StillAdmin bit = 0, @Archived bit, @RunState varchar(9) = NULL;

    BEGIN TRY
        BEGIN TRANSACTION;

        SELECT @Archived = IsArchived
        FROM dbo.Projects WITH (UPDLOCK, HOLDLOCK)
        WHERE ProjectId = @TargetId;

        -- The run again, under the project lock (it may have been deleted by retention meanwhile).
        SELECT @RunState = State
        FROM dbo.TrainingRuns WITH (UPDLOCK, HOLDLOCK)
        WHERE TrainingRunId = @TargetRunId AND ProjectId = @TargetId;

        SELECT @StillAdmin = 1
        FROM internal.tvf_ValidSession(@TokenHash, @Now)
        WHERE UserId = @ActorId AND Role = 'Admin';

        IF @StillAdmin = 0
            SET @Status = 1;
        ELSE IF @RunState IS NULL
            SET @Status = 4;
        ELSE IF @Archived = 1
            SET @Status = 6;
        ELSE IF @RunState <> 'running'
            SET @Status = 5;
        ELSE
        BEGIN
            UPDATE dbo.TrainingRuns
            SET State = @State9, FinishedAt = @Now, DurationMs = @NewDuration, ErrorCode = @NewError
            WHERE TrainingRunId = @TargetRunId;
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

CREATE PROCEDURE app.usp_TrainingRuns_Complete
    @SessionToken    binary(32),
    @TrainingRunId   bigint,
    @TruePositives   int,
    @FalseNegatives  int,
    @FalsePositives  int,
    @TrueNegatives   int,
    @AurocPermyriad  smallint,
    @PatchcoreSha256 binary(32),
    @PatchcoreSize   bigint,
    @SegformerSha256 binary(32),
    @SegformerSize   bigint,
    @UnetppSha256    binary(32),
    @UnetppSize      bigint,
    @MetaSha256      binary(32),
    @MetaSize        bigint,
    @DurationMs      int,
    @EngineVersion   nvarchar(21),    -- one longer than its column; nvarchar for the reason given at @ErrorCode
    @Report          nvarchar(max)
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
    DECLARE @TargetRunId bigint = @TrainingRunId;
    DECLARE @NewTp int = @TruePositives;
    DECLARE @NewFn int = @FalseNegatives;
    DECLARE @NewFp int = @FalsePositives;
    DECLARE @NewTn int = @TrueNegatives;
    DECLARE @NewAuroc smallint = @AurocPermyriad;
    DECLARE @NewPatchcoreSha binary(32) = @PatchcoreSha256;
    DECLARE @NewPatchcoreSize bigint = @PatchcoreSize;
    DECLARE @NewSegformerSha binary(32) = @SegformerSha256;
    DECLARE @NewSegformerSize bigint = @SegformerSize;
    DECLARE @NewUnetppSha binary(32) = @UnetppSha256;
    DECLARE @NewUnetppSize bigint = @UnetppSize;
    DECLARE @NewMetaSha binary(32) = @MetaSha256;
    DECLARE @NewMetaSize bigint = @MetaSize;
    DECLARE @NewDuration int = @DurationMs;
    -- Checked as varchar (the column's type), after making sure the conversion changed nothing:
    -- a character with no ASCII form would otherwise become its best-fit lookalike and pass.
    DECLARE @EngineText nvarchar(21) = @EngineVersion;
    DECLARE @NewEngine varchar(21) = CAST(@EngineText AS varchar(21));
    DECLARE @NewReport nvarchar(max) = @Report;

    DECLARE @Now datetime2(3) = SYSUTCDATETIME();

    DECLARE @ActorId int, @ActorKey varchar(50);
    EXEC internal.usp_Session_RequireAdmin @TokenHash, @Now, @ActorId OUTPUT, @ActorKey OUTPUT;

    IF @ActorId IS NULL
    BEGIN
        SELECT CAST(1 AS tinyint) AS Status, CAST(NULL AS bigint) AS ModelId, CAST(NULL AS int) AS Version, CAST(NULL AS varchar(10)) AS State;
        RETURN;
    END;

    IF @TargetRunId IS NULL
       OR @NewTp IS NULL OR @NewTp < 0
       OR @NewFn IS NULL OR @NewFn < 0
       OR @NewFp IS NULL OR @NewFp < 0
       OR @NewTn IS NULL OR @NewTn < 0
       OR @NewAuroc NOT BETWEEN 0 AND 10000   -- NULL is allowed: the AUROC could not be measured
       OR @NewPatchcoreSha IS NULL OR @NewSegformerSha IS NULL OR @NewUnetppSha IS NULL OR @NewMetaSha IS NULL
       OR @NewPatchcoreSize IS NULL OR @NewPatchcoreSize NOT BETWEEN 1 AND 2147483648
       OR @NewSegformerSize IS NULL OR @NewSegformerSize NOT BETWEEN 1 AND 2147483648
       OR @NewUnetppSize IS NULL OR @NewUnetppSize NOT BETWEEN 1 AND 2147483648
       OR @NewMetaSize IS NULL OR @NewMetaSize NOT BETWEEN 1 AND 2147483648
       OR @NewDuration IS NULL OR @NewDuration < 0
       OR @NewEngine IS NULL OR DATALENGTH(@NewEngine) NOT BETWEEN 1 AND 20
       OR CAST(@NewEngine AS nvarchar(21)) COLLATE Latin1_General_100_BIN2 <> @EngineText
       OR @NewEngine COLLATE Latin1_General_100_BIN2 LIKE '%[^0-9A-Za-z.+_-]%'
       -- DATALENGTH first: ISJSON is not run on an oversized text.
       OR @NewReport IS NULL OR DATALENGTH(@NewReport) > 524288 OR ISJSON(@NewReport) <> 1
    BEGIN
        SELECT CAST(2 AS tinyint) AS Status, CAST(NULL AS bigint) AS ModelId, CAST(NULL AS int) AS Version, CAST(NULL AS varchar(10)) AS State;
        RETURN;
    END;

    -- The project of the run, without a lock (it never changes): the project row is locked first.
    DECLARE @TargetId int;
    SELECT @TargetId = ProjectId FROM dbo.TrainingRuns WHERE TrainingRunId = @TargetRunId;

    IF @TargetId IS NULL
    BEGIN
        SELECT CAST(4 AS tinyint) AS Status, CAST(NULL AS bigint) AS ModelId, CAST(NULL AS int) AS Version, CAST(NULL AS varchar(10)) AS State;
        RETURN;
    END;

    DECLARE @Status tinyint, @StillAdmin bit = 0, @Archived bit, @RunState varchar(9) = NULL,
            @RunKey uniqueidentifier, @RunStamp binary(32), @RunTestOk int, @RunTestDefect int,
            @ModelId bigint = NULL, @Version int = NULL, @ModelState varchar(10) = NULL;
    DECLARE @Removed TABLE (ModelKey uniqueidentifier NOT NULL);

    BEGIN TRY
        BEGIN TRANSACTION;

        -- Lock order (header): the project row first. Every write of this project's runs and
        -- models waits here, so the version and the champion / challenger below cannot be overtaken.
        SELECT @Archived = IsArchived
        FROM dbo.Projects WITH (UPDLOCK, HOLDLOCK)
        WHERE ProjectId = @TargetId;

        SELECT @RunState = State, @RunKey = ModelKey, @RunStamp = DatasetStamp,
               @RunTestOk = TestOkCount, @RunTestDefect = TestDefectCount
        FROM dbo.TrainingRuns WITH (UPDLOCK, HOLDLOCK)
        WHERE TrainingRunId = @TargetRunId AND ProjectId = @TargetId;

        SELECT @StillAdmin = 1
        FROM internal.tvf_ValidSession(@TokenHash, @Now)
        WHERE UserId = @ActorId AND Role = 'Admin';

        IF @StillAdmin = 0
            SET @Status = 1;
        ELSE IF @RunState IS NULL
            SET @Status = 4;
        -- The confusion matrix must cover exactly the test set the database counted at start.
        ELSE IF CAST(@NewTp AS bigint) + @NewFn <> @RunTestDefect OR CAST(@NewFp AS bigint) + @NewTn <> @RunTestOk
            SET @Status = 2;
        ELSE IF @Archived = 1
            SET @Status = 6;
        ELSE IF @RunState <> 'running'
            SET @Status = 5;
        ELSE
        BEGIN
            -- Never reused: the highest version is never deleted (header).
            SELECT @Version = ISNULL(MAX(m.Version), 0) + 1 FROM dbo.Models AS m WITH (FORCESEEK) WHERE m.ProjectId = @TargetId;

            IF EXISTS (SELECT 1 FROM dbo.Models AS m WITH (FORCESEEK) WHERE m.ProjectId = @TargetId AND m.State = 'champion')
            BEGIN
                SET @ModelState = 'challenger';

                -- The previous challenger is replaced (first, for the filtered unique index).
                UPDATE m
                SET State = 'archived', UpdatedAt = @Now
                FROM dbo.Models AS m WITH (FORCESEEK)
                WHERE m.ProjectId = @TargetId AND m.State = 'challenger';
            END
            ELSE
                SET @ModelState = 'champion';

            UPDATE dbo.TrainingRuns
            SET State = 'succeeded', FinishedAt = @Now, DurationMs = @NewDuration, EngineVersion = @NewEngine
            WHERE TrainingRunId = @TargetRunId;

            INSERT INTO dbo.Models (ProjectId, Version, State, ModelKey, TrainingRunId, DatasetStamp,
                                    TestOkCount, TestDefectCount, TruePositives, FalseNegatives, FalsePositives, TrueNegatives,
                                    AurocPermyriad, PatchcoreSha256, SegformerSha256, UnetppSha256, MetaSha256,
                                    PatchcoreSize, SegformerSize, UnetppSize, MetaSize,
                                    EngineVersion, Report, CreatedByUserId, CreatedAt, UpdatedAt)
            VALUES (@TargetId, @Version, @ModelState, @RunKey, @TargetRunId, @RunStamp,
                    @RunTestOk, @RunTestDefect, @NewTp, @NewFn, @NewFp, @NewTn,
                    @NewAuroc, @NewPatchcoreSha, @NewSegformerSha, @NewUnetppSha, @NewMetaSha,
                    @NewPatchcoreSize, @NewSegformerSize, @NewUnetppSize, @NewMetaSize,
                    @NewEngine, @NewReport, @ActorId, @Now, @Now);
            SET @ModelId = CAST(SCOPE_IDENTITY() AS bigint);

            -- Pruning: the champion, the challenger and the newest 3 archived models are kept.
            DELETE m
            OUTPUT deleted.ModelKey INTO @Removed (ModelKey)
            FROM dbo.Models AS m WITH (FORCESEEK)
            WHERE m.ProjectId = @TargetId
              AND m.State = 'archived'
              AND m.ModelId NOT IN (SELECT TOP (3) k.ModelId
                                    FROM dbo.Models AS k WITH (FORCESEEK)
                                    WHERE k.ProjectId = @TargetId AND k.State = 'archived'
                                    ORDER BY k.Version DESC);

            SET @Status = 0;
        END;

        COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH;

    IF @Status <> 0
    BEGIN
        SELECT @Status AS Status, CAST(NULL AS bigint) AS ModelId, CAST(NULL AS int) AS Version, CAST(NULL AS varchar(10)) AS State;
        RETURN;
    END;

    SELECT @Status AS Status, @ModelId AS ModelId, @Version AS Version, @ModelState AS State;

    SELECT ModelKey FROM @Removed;
END;
GO

CREATE PROCEDURE app.usp_TrainingRuns_List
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

    -- An archived project can still be read.
    IF NOT EXISTS (SELECT 1 FROM dbo.Projects WHERE ProjectId = @TargetId)
    BEGIN
        SELECT CAST(4 AS tinyint) AS Status;
        RETURN;
    END;

    SELECT CAST(0 AS tinyint) AS Status;

    SELECT TOP (50)
           r.TrainingRunId, r.State, r.StartedAt, r.FinishedAt, u.Username AS StartedBy,
           r.EvaluationVerdict, r.EvaluationWarningCount, r.Seed, r.MaxMissRatePermille,
           r.TrainOkCount, r.TrainDefectCount, r.TestOkCount, r.TestDefectCount,
           r.DurationMs, r.ErrorCode, m.ModelId, m.Version AS ModelVersion
    FROM dbo.TrainingRuns AS r
    JOIN dbo.Users AS u ON u.UserId = r.StartedByUserId
    LEFT JOIN dbo.Models AS m ON m.TrainingRunId = r.TrainingRunId
    WHERE r.ProjectId = @TargetId
    ORDER BY r.TrainingRunId DESC;
END;
GO

/* ------------------------------------------------------------------------------------------
   app: models (Admin only)
------------------------------------------------------------------------------------------ */

CREATE PROCEDURE app.usp_Models_List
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

        -- The current stamp, once, under the project lock (as in usp_DatasetEvaluations_List).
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

    SELECT m.ModelId, m.Version, m.State, m.ModelKey, m.TrainingRunId, m.CreatedAt, u.Username AS CreatedBy,
           m.TestOkCount, m.TestDefectCount, m.TruePositives, m.FalseNegatives, m.FalsePositives, m.TrueNegatives,
           m.AurocPermyriad, m.EngineVersion,
           CAST(CASE WHEN m.DatasetStamp = @Stamp THEN 1 ELSE 0 END AS bit) AS DatasetIsCurrent
    FROM dbo.Models AS m
    JOIN dbo.Users AS u ON u.UserId = m.CreatedByUserId
    WHERE m.ProjectId = @TargetId
    ORDER BY m.Version DESC;
END;
GO

CREATE PROCEDURE app.usp_Models_Get
    @SessionToken binary(32),
    @ModelId      bigint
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
    DECLARE @TargetModelId bigint = @ModelId;

    DECLARE @Now datetime2(3) = SYSUTCDATETIME();

    DECLARE @ActorId int, @ActorKey varchar(50);
    EXEC internal.usp_Session_RequireAdmin @TokenHash, @Now, @ActorId OUTPUT, @ActorKey OUTPUT;

    IF @ActorId IS NULL
    BEGIN
        SELECT CAST(1 AS tinyint) AS Status;
        RETURN;
    END;

    IF @TargetModelId IS NULL
    BEGIN
        SELECT CAST(2 AS tinyint) AS Status;
        RETURN;
    END;

    -- The project of the model, without a lock (it never changes): the project row is locked first.
    DECLARE @TargetId int;
    SELECT @TargetId = ProjectId FROM dbo.Models WHERE ModelId = @TargetModelId;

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

    -- Read once into a table variable: the model may be removed by pruning at any moment, and
    -- the status must describe the row that is returned.
    DECLARE @Row TABLE (
        ModelId bigint NOT NULL, Version int NOT NULL, State varchar(10) COLLATE Latin1_General_100_BIN2 NOT NULL,
        ModelKey uniqueidentifier NOT NULL, TrainingRunId bigint NOT NULL, CreatedAt datetime2(3) NOT NULL,
        CreatedBy nvarchar(50) NOT NULL, TestOkCount int NOT NULL, TestDefectCount int NOT NULL,
        TruePositives int NOT NULL, FalseNegatives int NOT NULL, FalsePositives int NOT NULL, TrueNegatives int NOT NULL,
        AurocPermyriad smallint NULL, EngineVersion varchar(20) COLLATE Latin1_General_100_BIN2 NOT NULL,
        DatasetIsCurrent bit NOT NULL, ProjectId int NOT NULL,
        PatchcoreSha256 binary(32) NOT NULL, SegformerSha256 binary(32) NOT NULL,
        UnetppSha256 binary(32) NOT NULL, MetaSha256 binary(32) NOT NULL,
        PatchcoreSize bigint NOT NULL, SegformerSize bigint NOT NULL, UnetppSize bigint NOT NULL, MetaSize bigint NOT NULL,
        Report nvarchar(max) NOT NULL);

    INSERT INTO @Row
    SELECT m.ModelId, m.Version, m.State, m.ModelKey, m.TrainingRunId, m.CreatedAt, u.Username,
           m.TestOkCount, m.TestDefectCount, m.TruePositives, m.FalseNegatives, m.FalsePositives, m.TrueNegatives,
           m.AurocPermyriad, m.EngineVersion,
           CAST(CASE WHEN m.DatasetStamp = @Stamp THEN 1 ELSE 0 END AS bit),
           m.ProjectId, m.PatchcoreSha256, m.SegformerSha256, m.UnetppSha256, m.MetaSha256,
           m.PatchcoreSize, m.SegformerSize, m.UnetppSize, m.MetaSize, m.Report
    FROM dbo.Models AS m
    JOIN dbo.Users AS u ON u.UserId = m.CreatedByUserId
    WHERE m.ModelId = @TargetModelId;

    IF NOT EXISTS (SELECT 1 FROM @Row)
    BEGIN
        SELECT CAST(4 AS tinyint) AS Status;
        RETURN;
    END;

    SELECT CAST(0 AS tinyint) AS Status;

    SELECT ModelId, Version, State, ModelKey, TrainingRunId, CreatedAt, CreatedBy,
           TestOkCount, TestDefectCount, TruePositives, FalseNegatives, FalsePositives, TrueNegatives,
           AurocPermyriad, EngineVersion, DatasetIsCurrent, ProjectId,
           PatchcoreSha256, SegformerSha256, UnetppSha256, MetaSha256,
           PatchcoreSize, SegformerSize, UnetppSize, MetaSize, Report
    FROM @Row;
END;
GO

CREATE PROCEDURE app.usp_Models_SetChampion
    @SessionToken binary(32),
    @ModelId      bigint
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
    DECLARE @TargetModelId bigint = @ModelId;

    DECLARE @Now datetime2(3) = SYSUTCDATETIME();

    DECLARE @ActorId int, @ActorKey varchar(50);
    EXEC internal.usp_Session_RequireAdmin @TokenHash, @Now, @ActorId OUTPUT, @ActorKey OUTPUT;

    IF @ActorId IS NULL
    BEGIN
        SELECT CAST(1 AS tinyint) AS Status;
        RETURN;
    END;

    IF @TargetModelId IS NULL
    BEGIN
        SELECT CAST(2 AS tinyint) AS Status;
        RETURN;
    END;

    -- The project of the model, without a lock (it never changes): the project row is locked first.
    DECLARE @TargetId int;
    SELECT @TargetId = ProjectId FROM dbo.Models WHERE ModelId = @TargetModelId;

    IF @TargetId IS NULL
    BEGIN
        SELECT CAST(4 AS tinyint) AS Status;
        RETURN;
    END;

    DECLARE @Status tinyint, @StillAdmin bit = 0, @Archived bit, @ModelState varchar(10) = NULL;
    DECLARE @Removed TABLE (ModelKey uniqueidentifier NOT NULL);

    BEGIN TRY
        BEGIN TRANSACTION;

        -- Lock order (header): the project row first.
        SELECT @Archived = IsArchived
        FROM dbo.Projects WITH (UPDLOCK, HOLDLOCK)
        WHERE ProjectId = @TargetId;

        -- The model again, under the project lock (it may have been pruned meanwhile).
        SELECT @ModelState = State
        FROM dbo.Models WITH (UPDLOCK, HOLDLOCK)
        WHERE ModelId = @TargetModelId AND ProjectId = @TargetId;

        SELECT @StillAdmin = 1
        FROM internal.tvf_ValidSession(@TokenHash, @Now)
        WHERE UserId = @ActorId AND Role = 'Admin';

        IF @StillAdmin = 0
            SET @Status = 1;
        ELSE IF @ModelState IS NULL
            SET @Status = 4;
        ELSE IF @Archived = 1
            SET @Status = 6;
        ELSE IF @ModelState = 'champion'
            SET @Status = 0;   -- already so: nothing is written
        ELSE
        BEGIN
            -- The former champion first, for the filtered unique index.
            UPDATE m
            SET State = 'archived', UpdatedAt = @Now
            FROM dbo.Models AS m WITH (FORCESEEK)
            WHERE m.ProjectId = @TargetId AND m.State = 'champion';

            UPDATE dbo.Models
            SET State = 'champion', UpdatedAt = @Now
            WHERE ModelId = @TargetModelId;

            -- Pruning: the champion, the challenger and the newest 3 archived models are kept.
            DELETE m
            OUTPUT deleted.ModelKey INTO @Removed (ModelKey)
            FROM dbo.Models AS m WITH (FORCESEEK)
            WHERE m.ProjectId = @TargetId
              AND m.State = 'archived'
              AND m.ModelId NOT IN (SELECT TOP (3) k.ModelId
                                    FROM dbo.Models AS k WITH (FORCESEEK)
                                    WHERE k.ProjectId = @TargetId AND k.State = 'archived'
                                    ORDER BY k.Version DESC);

            SET @Status = 0;
        END;

        COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH;

    SELECT @Status AS Status;

    IF @Status = 0
        SELECT ModelKey FROM @Removed;
END;
GO

-- No new grants: GRANT EXECUTE ON SCHEMA::app TO licenta_app (001) covers the procedures above;
-- dbo.TrainingRuns and dbo.Models are reached only through ownership chaining.

INSERT INTO dbo.SchemaVersion (Version, Description) VALUES (5, N'Initial training: training runs and models');
GO
