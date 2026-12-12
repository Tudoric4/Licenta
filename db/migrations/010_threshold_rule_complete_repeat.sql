/*
    Migration 010 - the automatic decision-threshold rule, and a result that is not lost when the
    database cannot be reached at the moment a training ends.
    Contract: docs/antrenare.md, section "Baza de date" (the parts about migration 010). Target:
    SQL Server 2019+ (Express). Requires migration 009.

    Runs in the current database. Batches are separated by GO on its own line; the runner
    (db/setup.ps1, test fixtures) executes all batches on one connection inside one
    transaction, so this file contains no BEGIN TRAN / COMMIT of its own. It applies on top of a
    database at version 9 that already holds data: no row is changed. Every run recorded so far
    keeps the miss rate it was started with.

    What changes.

    1. The threshold rule of a run. dbo.TrainingRuns.MaxMissRatePermille becomes nullable:
       NULL means the automatic rule (the threshold where missed defects and false rejects
       together are fewest on validation), a value from 0 to 200 the limit on missed defects, as
       before. The CHECK of the column is unchanged (it already lets NULL through).
       - app.usp_TrainingRuns_Start accepts @MaxMissRatePermille NULL (the other parameters are
         still required) and stores it. Re-stated in full: the text of 006 with one condition
         less.
       - app.usp_TrainingRuns_List returns it, NULL included. Re-stated in full: the text of 006
         with the column of its table variable nullable.
       - app.usp_Retraining_Begin (009) is not changed: it already copies the value of the
         Champion's run into a nullable local and returns it as it is, so a re-training of a
         Champion trained with the automatic rule gets NULL and uses the automatic rule too.

    2. app.usp_TrainingRuns_Complete recognises its own repetition. Until now a second call for
       a run that was already recorded answered 5, exactly like a call for a run another start
       had closed; an application whose first call was applied but whose answer was lost (the
       connection failed in between) could not tell the two apart, so it could not repeat the
       call, and the model files of a recorded model had nothing to say they were. From here on:
       - a call for a run that is 'succeeded' and whose model holds exactly what this call
         sends (the confusion matrix, the AUROC, the four SHA-256 values and sizes, the engine
         version and the report, compared byte for byte) answers 0 with that model's id, its
         version and its state now, and an empty list of removed keys. It writes nothing: no
         second model, no state change, no timestamp. The duration is not compared (it is a
         property of the call, not of the model) and is not stored again;
       - anything else about a run that is not running is still 5: a run closed as failed,
         cancelled or abandoned, a succeeded run whose model differs in any value, a succeeded
         run whose model was pruned.
       The repetition is recognised before the archived check (6): it writes nothing, and the
       answer 6 would tell the application that its files belong to no model.
       What it is not: a way to learn anything. The caller needs an Admin session (checked
       first, and again under the locks, as before) and must present every value of the model;
       it gets back the id, the version and the state of that model, which
       app.usp_Models_List gives the same session anyway. Two calls for one run are serialized
       on the project's row (the first statement of the transaction), so the second one always
       sees what the first one did: one model, however many calls arrive at once.

    Security model: unchanged from 001-009 (see their headers).
    - Every procedure re-stated here still requires a valid session with the Admin role
      (internal.usp_Session_RequireAdmin) before anything else, and checks it again inside its
      transaction and under its locks.
    - Secrets (the session token, the lease token) become their SHA2_256 hashes in local
      variables in the first DECLAREs and appear in no other statement and in no function call
      after that (SQL Server keeps parameter values in execution plans).
    - No dynamic SQL. No OPTION (RECOMPILE). Parameters are copied into locals in the first
      DECLAREs; no statement uses a parameter.
    - No procedure runs inside a caller's transaction (THROW 50002), as in 002.
    - No new object, no new grant, no new way for a table to grow: the repeated call inserts
      nothing, and dbo.TrainingRuns still gets rows only from usp_TrainingRuns_Start.

    Lock order: unchanged (the rule of 005). The new branch of usp_TrainingRuns_Complete reads
    one row of dbo.Models through UQ_Models_TrainingRun while it holds the project's row and
    the run's row, the order in which the existing branch inserts that row.
*/

IF OBJECT_ID(N'dbo.SchemaVersion', N'U') IS NULL
    THROW 50000, N'Migration 010 requires migration 009, which has not been applied to this database.', 1;
IF NOT EXISTS (SELECT 1 FROM dbo.SchemaVersion WHERE Version = 9)
    THROW 50000, N'Migration 010 requires migration 009, which has not been applied to this database.', 1;
IF EXISTS (SELECT 1 FROM dbo.SchemaVersion WHERE Version >= 10)
    THROW 50000, N'Migration 010 has already been applied to this database.', 1;
GO

/* ------------------------------------------------------------------------------------------
   dbo.TrainingRuns: the threshold rule
------------------------------------------------------------------------------------------ */

-- NULL: the automatic rule. The type and CK_TrainingRuns_MaxMissRatePermille (0 to 200) stay
-- as they are; the column is in no index. No row changes.
ALTER TABLE dbo.TrainingRuns ALTER COLUMN MaxMissRatePermille smallint NULL;
GO

/* ------------------------------------------------------------------------------------------
   app: training runs (Admin only)
   Check order of usp_TrainingRuns_Start (docs/antrenare.md): authorization (1), input (2),
   existence (4), archived (6), the gate (5), then a live run (7).
------------------------------------------------------------------------------------------ */

-- Body of 006 with one change: @MaxMissRatePermille may be NULL (the automatic rule). A value
-- is still refused outside 0 to 200.
ALTER PROCEDURE app.usp_TrainingRuns_Start
    @SessionToken        binary(32),
    @ProjectId           int,
    @DatasetStamp        binary(32),
    @ModelKey            uniqueidentifier,
    @Seed                int,
    @MaxMissRatePermille smallint,
    @LeaseToken          binary(32)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    -- Never inside a caller's transaction (see the header of 002).
    SET IMPLICIT_TRANSACTIONS OFF;
    IF @@TRANCOUNT > 0
        THROW 50002, N'This procedure cannot be called inside a transaction.', 1;

    -- Parameters -> locals. No statement below uses a parameter. The two secrets (the session
    -- token and the lease token) exist from here on only as their hashes.
    DECLARE @TokenHash binary(32) = CAST(HASHBYTES('SHA2_256', @SessionToken) AS binary(32));
    DECLARE @LeaseHash binary(32) = CAST(HASHBYTES('SHA2_256', @LeaseToken) AS binary(32));
    DECLARE @TargetId int = @ProjectId;
    DECLARE @ClientStamp binary(32) = @DatasetStamp;
    DECLARE @NewKey uniqueidentifier = @ModelKey;
    DECLARE @NewSeed int = @Seed;
    DECLARE @NewMaxMiss smallint = @MaxMissRatePermille;

    DECLARE @Now datetime2(3) = SYSUTCDATETIME();

    -- The lease time: a running run whose lease was renewed in the last 60 seconds is live.
    -- (The same literal is in usp_TrainingRuns_List; the application renews every 15 seconds.)
    -- @Now is read before any lock is waited for, so it can only be earlier than the moment of
    -- the comparison below: that makes a run look more recent, never staler, than it is.
    DECLARE @LiveSince datetime2(3) = DATEADD(second, -60, @Now);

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
       OR @NewMaxMiss NOT BETWEEN 0 AND 200   -- NULL is allowed: the automatic threshold rule
       OR @LeaseHash IS NULL  -- the hash of NULL is NULL: no lease token was sent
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
            @RunningBeat datetime2(3) = NULL, @RunId bigint = NULL;
    DECLARE @Abandoned TABLE (ModelKey uniqueidentifier NOT NULL);

    BEGIN TRY
        BEGIN TRANSACTION;

        -- Lock order (header of 005): the project row first, held to the end. Every procedure
        -- that changes the dataset or saves an evaluation takes this lock first, so from here to
        -- COMMIT neither the dataset nor the project's evaluations can change: the gate checked
        -- below is the gate of the state the run is recorded for.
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
                -- The run of this project that is still running, if there is one (at most one:
                -- UQ_TrainingRuns_Running). UPDLOCK: its row stays locked to the end of the
                -- transaction, so a heartbeat that arrives now waits and then sees the outcome.
                -- The lease is compared after the read, not in the WHERE clause, so that the
                -- lock on the row does not depend on whether the lease is fresh.
                SELECT @RunningBeat = r.HeartbeatAt
                FROM dbo.TrainingRuns AS r WITH (UPDLOCK, FORCESEEK)
                WHERE r.ProjectId = @TargetId AND r.State = 'running';

                -- 7: the project is being trained by an application that is alive. Nothing is
                -- written. (No running run, or one without a lease: NULL, which is not live.)
                IF @RunningBeat > @LiveSince
                BEGIN
                    SET @Status = 7;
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

                    -- A run left running whose lease is stale belongs to an application that
                    -- went away: it is closed, and its folder, which nothing owns any more, is
                    -- returned for deletion.
                    UPDATE r
                    SET State = 'abandoned', FinishedAt = @Now
                    OUTPUT inserted.ModelKey INTO @Abandoned (ModelKey)
                    FROM dbo.TrainingRuns AS r WITH (FORCESEEK)
                    WHERE r.ProjectId = @TargetId AND r.State = 'running';

                    -- The new run starts with a fresh lease.
                    INSERT INTO dbo.TrainingRuns (ProjectId, State, ModelKey, DatasetStamp, EvaluationId, EvaluationVerdict,
                                                  EvaluationWarningCount, Seed, MaxMissRatePermille,
                                                  TrainOkCount, TrainDefectCount, TestOkCount, TestDefectCount,
                                                  StartedByUserId, StartedAt, LeaseHash, HeartbeatAt)
                    VALUES (@TargetId, 'running', @NewKey, @CurrentStamp, @EvaluationId, @EvaluationVerdict,
                            @EvaluationWarnings, @NewSeed, @NewMaxMiss,
                            @TrainOk, @TrainDefect, @TestOk, @TestDefect,
                            @ActorId, @Now, @LeaseHash, @Now);
                    SET @RunId = CAST(SCOPE_IDENTITY() AS bigint);

                    -- Retention: the newest 50 runs of the project are kept, and every run that
                    -- still has a model (at most 5, see the pruning of dbo.Models).
                    -- The hint names the index (005 had a bare FORCESEEK here): the rows to
                    -- delete must be found through the project's own range of
                    -- IX_TrainingRuns_Project. A bare FORCESEEK is also satisfied by a seek on
                    -- the primary key (TrainingRunId < ...), which walks the old runs of every
                    -- project and waits at a row another project's start is deleting, while that
                    -- start waits for the ModelKey range this one holds: a deadlock that was
                    -- seen with two projects that prune at the same time.
                    DELETE r
                    FROM dbo.TrainingRuns AS r WITH (FORCESEEK (IX_TrainingRuns_Project (ProjectId, TrainingRunId)))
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

-- Body of 006 with one change: MaxMissRatePermille of the table variable is nullable.
ALTER PROCEDURE app.usp_TrainingRuns_List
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

    -- The lease time: a running run whose lease was renewed in the last 60 seconds is live.
    -- (The same literal is in usp_TrainingRuns_Start.)
    DECLARE @LiveSince datetime2(3) = DATEADD(second, -60, @Now);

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

    -- Two statements (header, "Two things about the locks of 005"): the runs first, into a table
    -- variable, and only then their models. A single statement holds the lock of the run row it
    -- is at while it waits for that run's model row, which a completion has just inserted and
    -- still holds while it wants the run row: a deadlock, with the reader as the victim.
    -- The columns keep the types and collations of dbo.TrainingRuns and dbo.Users, so the rows
    -- returned below look as they did when they came from the tables.
    DECLARE @Runs TABLE (
        TrainingRunId          bigint       NOT NULL PRIMARY KEY,
        State                  varchar(9)   COLLATE Latin1_General_100_BIN2 NOT NULL,
        StartedAt              datetime2(3) NOT NULL,
        FinishedAt             datetime2(3) NULL,
        StartedBy              nvarchar(50) COLLATE DATABASE_DEFAULT NOT NULL,
        EvaluationVerdict      varchar(6)   COLLATE Latin1_General_100_BIN2 NOT NULL,
        EvaluationWarningCount int          NOT NULL,
        Seed                   int          NOT NULL,
        MaxMissRatePermille    smallint     NULL,
        TrainOkCount           int          NOT NULL,
        TrainDefectCount       int          NOT NULL,
        TestOkCount            int          NOT NULL,
        TestDefectCount        int          NOT NULL,
        DurationMs             int          NULL,
        ErrorCode              varchar(40)  COLLATE Latin1_General_100_BIN2 NULL,
        IsLive                 bit          NOT NULL);

    -- IsLive: running, with a lease renewed within the lease time. What a start would decide at
    -- this moment; a start decides again, under its locks. The lease hash is never read out.
    INSERT INTO @Runs (TrainingRunId, State, StartedAt, FinishedAt, StartedBy,
                       EvaluationVerdict, EvaluationWarningCount, Seed, MaxMissRatePermille,
                       TrainOkCount, TrainDefectCount, TestOkCount, TestDefectCount,
                       DurationMs, ErrorCode, IsLive)
    SELECT TOP (50)
           r.TrainingRunId, r.State, r.StartedAt, r.FinishedAt, u.Username,
           r.EvaluationVerdict, r.EvaluationWarningCount, r.Seed, r.MaxMissRatePermille,
           r.TrainOkCount, r.TrainDefectCount, r.TestOkCount, r.TestDefectCount,
           r.DurationMs, r.ErrorCode,
           CAST(CASE WHEN r.State = 'running' AND r.HeartbeatAt > @LiveSince THEN 1 ELSE 0 END AS bit)
    FROM dbo.TrainingRuns AS r
    JOIN dbo.Users AS u ON u.UserId = r.StartedByUserId
    WHERE r.ProjectId = @TargetId
    ORDER BY r.TrainingRunId DESC;

    SELECT CAST(0 AS tinyint) AS Status;

    -- The models of those runs. This statement holds no lock on dbo.TrainingRuns: where it waits
    -- for a model row, it waits holding nothing. It runs at a later moment than the read above,
    -- so a model is attached only to a run that was already succeeded then; a run completed in
    -- between stays as it was read (running, no model) and gets its model in the next list. A
    -- succeeded run whose model was pruned meanwhile has none, as it always could.
    SELECT x.TrainingRunId, x.State, x.StartedAt, x.FinishedAt, x.StartedBy,
           x.EvaluationVerdict, x.EvaluationWarningCount, x.Seed, x.MaxMissRatePermille,
           x.TrainOkCount, x.TrainDefectCount, x.TestOkCount, x.TestDefectCount,
           x.DurationMs, x.ErrorCode, m.ModelId, m.Version AS ModelVersion, x.IsLive
    FROM @Runs AS x
    LEFT JOIN dbo.Models AS m ON m.TrainingRunId = x.TrainingRunId AND x.State = 'succeeded'
    ORDER BY x.TrainingRunId DESC;
END;
GO

-- Records the model of a run. Body of 005 with one new branch: a call that repeats one already
-- applied is recognised and answered as that success (header, point 2).
-- Status: 0 with ModelId, Version, State and, second, the keys of the models pruned by this
-- call (none for a repeated call); 1; 2 invalid input, or a confusion matrix that does not
-- cover the test set of the run; 4 no such run; 6 the project is archived; 5 the run is not
-- running and this call does not repeat the one that recorded its model.
ALTER PROCEDURE app.usp_TrainingRuns_Complete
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
        ELSE IF @RunState = 'succeeded'
        BEGIN
            -- The run already has its model. This call is the same success only if it presents
            -- exactly what that model holds: every value the first call stored except the
            -- duration, compared exactly (the engine version in a binary collation and by its
            -- length, the report through its length and its hash, so that neither case nor
            -- trailing spaces can pass for equal). Nothing is written. Before the archived
            -- check: an answer of 6 would say that the files of a recorded model are nobody's.
            -- One seek on UQ_Models_TrainingRun; the project's row and the run's row are held.
            DECLARE @NewReportHash binary(32) = CAST(HASHBYTES('SHA2_256', @NewReport) AS binary(32));

            SELECT @ModelId = m.ModelId, @Version = m.Version, @ModelState = m.State
            FROM dbo.Models AS m WITH (FORCESEEK (UQ_Models_TrainingRun (TrainingRunId)))
            WHERE m.TrainingRunId = @TargetRunId
              AND m.ProjectId = @TargetId
              AND m.TruePositives = @NewTp AND m.FalseNegatives = @NewFn
              AND m.FalsePositives = @NewFp AND m.TrueNegatives = @NewTn
              AND (m.AurocPermyriad = @NewAuroc OR (m.AurocPermyriad IS NULL AND @NewAuroc IS NULL))
              AND m.PatchcoreSha256 = @NewPatchcoreSha AND m.PatchcoreSize = @NewPatchcoreSize
              AND m.SegformerSha256 = @NewSegformerSha AND m.SegformerSize = @NewSegformerSize
              AND m.UnetppSha256 = @NewUnetppSha AND m.UnetppSize = @NewUnetppSize
              AND m.MetaSha256 = @NewMetaSha AND m.MetaSize = @NewMetaSize
              AND m.EngineVersion COLLATE Latin1_General_100_BIN2 = @NewEngine
              AND DATALENGTH(m.EngineVersion) = DATALENGTH(@NewEngine)
              AND DATALENGTH(m.Report) = DATALENGTH(@NewReport)
              AND CAST(HASHBYTES('SHA2_256', m.Report) AS binary(32)) = @NewReportHash;

            -- No such model (another result, or the model was pruned): refused as before this
            -- migration, in the same order (archived, then conflict).
            SET @Status = CASE WHEN @ModelId IS NOT NULL THEN 0 WHEN @Archived = 1 THEN 6 ELSE 5 END;
        END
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

-- No new grants: nothing new was created. dbo.TrainingRuns and dbo.Models are reached only
-- through ownership chaining.

INSERT INTO dbo.SchemaVersion (Version, Description) VALUES (10, N'Training: automatic threshold rule; a repeated completion is recognised');
GO
