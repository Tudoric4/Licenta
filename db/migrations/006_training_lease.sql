/*
    Migration 006 - the lease of a training run: one training per project at a time, and a
    training that no time limit stops.
    Contract: docs/antrenare.md. Target: SQL Server 2019+ (Express). Requires migration 005.

    Runs in the current database. Batches are separated by GO on its own line; the runner
    (db/setup.ps1, test fixtures) executes all batches on one connection inside one
    transaction, so this file contains no BEGIN TRAN / COMMIT of its own. It applies on top of a
    database at version 5 that already holds data: the runs that exist keep NULL in the two new
    columns, and such a run, if it is still running, is not live (the next start closes it as
    abandoned, exactly as 005 did).

    What changes. 005 assumed that a run left running has no owner, so a second start closed it
    as abandoned: it ended a training that was still going on. From here on a running run has a
    lease:
    - the application that starts a run chooses 32 random bytes, the lease token; the database
      keeps only their SHA-256 (dbo.TrainingRuns.LeaseHash);
    - while the training runs, the application renews the lease (app.usp_TrainingRuns_Heartbeat
      sets HeartbeatAt), every 15 seconds;
    - a running run whose lease was renewed in the last 60 seconds is live: a start for its
      project is refused with status 7 and writes nothing. A running run whose lease is older is
      stale: the start closes it as abandoned and returns its key, as before.
    The lease time (60 seconds) is one literal in each of the two procedures that compare with
    it, usp_TrainingRuns_Start and usp_TrainingRuns_List.
    usp_TrainingRuns_Finish and usp_TrainingRuns_Complete are not changed: they need a session
    and do not look at the lease.

    Security model: unchanged from 001-005 (see their headers), with one exception that is
    deliberate.
    - app.usp_TrainingRuns_Heartbeat takes NO session token. A training outlives the session it
      was started in (sessions expire; a training has no time limit), so the proof is the lease
      token: the caller must present the 32 bytes whose SHA-256 the start stored in the run's
      row. Why that is safe:
        - a caller without the lease token changes nothing: the only statement is an UPDATE
          whose WHERE clause requires the run's id, the state 'running' and the lease hash;
        - it updates one column (HeartbeatAt) of one existing row and inserts nothing, so no
          table can grow through it, and it writes no audit row;
        - the most it can do is keep its own run from being closed as abandoned. It cannot
          start, finish or complete a run, read anything, or touch another run;
        - every refusal is the same status (5): an unknown id, a wrong token and a closed run
          cannot be told apart, so it says nothing about which runs exist.
      The token is 32 random bytes: it cannot be guessed, and the database never stores it.
    - Every other procedure still requires a valid session with the Admin role
      (internal.usp_Session_RequireAdmin); write procedures check it again inside their
      transaction and under their locks.
    - The lease token is a secret, handled like the session token: in the first DECLAREs it
      becomes its SHA2_256 hash in a local variable, and the parameter appears in no other
      statement and in no function call after that (SQL Server keeps parameter values in
      execution plans).
    - No dynamic SQL. No OPTION (RECOMPILE). Parameters are copied into locals in the first
      DECLAREs; no statement uses a parameter.
    - No procedure runs inside a caller's transaction (THROW 50002), as in 002.
    - No new grants: the new procedure is in schema app, covered by the existing
      GRANT EXECUTE ON SCHEMA::app TO licenta_app; dbo.TrainingRuns is still reached only
      through ownership chaining.
    - Growth is bounded exactly as in 005: dbo.TrainingRuns gets rows only from
      usp_TrainingRuns_Start (an Admin session), which keeps the newest 50 runs of each project
      plus those that still have a model. The one procedure that can be called without a
      session adds no row to any table.

    Lock order: the rule of 005 holds for every procedure that takes more than one lock.
    usp_TrainingRuns_Start reads the running run of its project under the update lock on the
    project's row, with UPDLOCK on the run's row too, so a heartbeat for that run waits until
    the start commits and then sees the outcome: still running (the start was refused, the lease
    is renewed) or abandoned (status 5).
    usp_TrainingRuns_Heartbeat does not take the project lock, and cannot close a circle of
    waiting transactions: it is a single statement in its own transaction that locks a single
    row of dbo.TrainingRuns, found through the primary key, and waits for nothing after it has
    that lock. A transaction that holds only the lock everybody may be waiting for, and wants no
    other, is never part of a deadlock. This relies on HeartbeatAt being in no non-clustered
    index (an update of an indexed column would also lock index rows, which the procedures of
    005 take in the other order: index row first, then the table row). It must stay that way.

    Two things about the locks of 005 that the tests of this migration brought out:
    - The retention delete of usp_TrainingRuns_Start carried a bare FORCESEEK, which a seek on
      the primary key satisfies too; that plan walks old runs of other projects, and with the
      ModelKey range a start holds it deadlocked two projects that pruned at the same time
      (about one test run in six). The hint now names IX_TrainingRuns_Project, so a start
      reads only rows of its own project. What is left is the rare case the header of 005
      describes (each start holding the key range next to the row the other one deletes).
    - Not changed here: usp_TrainingRuns_List reads without a transaction, but under READ
      COMMITTED it still holds the lock of the run row it is at while it looks up that run's
      model. A completion that has inserted the model and now wants the run row closes the
      circle; the reader is chosen as the victim (error 1205) and the repository retries it
      once. The header of 005 says a list cannot be part of a deadlock: it can, as the victim.
*/

IF OBJECT_ID(N'dbo.SchemaVersion', N'U') IS NULL
    THROW 50000, N'Migration 006 requires migration 005, which has not been applied to this database.', 1;
IF NOT EXISTS (SELECT 1 FROM dbo.SchemaVersion WHERE Version = 5)
    THROW 50000, N'Migration 006 requires migration 005, which has not been applied to this database.', 1;
IF EXISTS (SELECT 1 FROM dbo.SchemaVersion WHERE Version >= 6)
    THROW 50000, N'Migration 006 has already been applied to this database.', 1;
GO

/* ------------------------------------------------------------------------------------------
   Schema changes
------------------------------------------------------------------------------------------ */

-- LeaseHash: SHA-256 of the lease token chosen by the application that started the run.
-- HeartbeatAt: when that application last proved it is alive (the start, then every renewal).
-- Both NULL for the runs recorded before this migration: such a run is never live.
-- HeartbeatAt is deliberately in no index (see the header, "Lock order").
ALTER TABLE dbo.TrainingRuns ADD
    LeaseHash   binary(32)   NULL,
    HeartbeatAt datetime2(3) NULL;
GO
-- A lease is whole: both values or neither.
ALTER TABLE dbo.TrainingRuns WITH CHECK ADD CONSTRAINT CK_TrainingRuns_Lease CHECK (
    (LeaseHash IS NULL AND HeartbeatAt IS NULL) OR (LeaseHash IS NOT NULL AND HeartbeatAt IS NOT NULL));
GO

/* ------------------------------------------------------------------------------------------
   app: training runs
   Check order of usp_TrainingRuns_Start (docs/antrenare.md): authorization (1), input (2),
   existence (4), archived (6), the gate (5), then a live run (7).
------------------------------------------------------------------------------------------ */

-- Body of 005, plus the lease: the new parameter, status 7 and the two columns of the new run.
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
       OR @NewMaxMiss IS NULL OR @NewMaxMiss NOT BETWEEN 0 AND 200
       OR @LeaseHash IS NULL   -- the hash of NULL is NULL: no lease token was sent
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

-- Renews the lease of a running run. NO session token, by design: see the header for why the
-- lease token is the proof and why that is safe.
-- Status: 0 renewed; 2 a NULL parameter; 5 there is no running run with this id and this lease
-- (an unknown id, a wrong token, a run that was closed or abandoned: not told apart).
CREATE PROCEDURE app.usp_TrainingRuns_Heartbeat
    @TrainingRunId bigint,
    @LeaseToken    binary(32)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    -- Never inside a caller's transaction (see the header of 002).
    SET IMPLICIT_TRANSACTIONS OFF;
    IF @@TRANCOUNT > 0
        THROW 50002, N'This procedure cannot be called inside a transaction.', 1;

    -- Parameters -> locals. No statement below uses a parameter. The lease token exists from
    -- here on only as its hash.
    DECLARE @LeaseHash binary(32) = CAST(HASHBYTES('SHA2_256', @LeaseToken) AS binary(32));
    DECLARE @RunId bigint = @TrainingRunId;

    DECLARE @Now datetime2(3) = SYSUTCDATETIME();

    IF @RunId IS NULL OR @LeaseHash IS NULL   -- the hash of NULL is NULL
    BEGIN
        SELECT CAST(2 AS tinyint) AS Status;
        RETURN;
    END;

    -- One statement, its own transaction, no project lock (header, "Lock order"): it locks the
    -- one row it finds through the primary key and waits for nothing else, so it cannot be part
    -- of a deadlock. The hint keeps that true whatever the statistics say: the row is always
    -- reached through PK_TrainingRuns, never through an index that other projects' rows are in.
    -- A row that is not running, or has another lease (NULL included), is not changed.
    UPDATE r
    SET HeartbeatAt = @Now
    FROM dbo.TrainingRuns AS r WITH (FORCESEEK (PK_TrainingRuns (TrainingRunId)))
    WHERE r.TrainingRunId = @RunId AND r.State = 'running' AND r.LeaseHash = @LeaseHash;

    DECLARE @Renewed int = @@ROWCOUNT;

    SELECT CAST(CASE WHEN @Renewed = 1 THEN 0 ELSE 5 END AS tinyint) AS Status;
END;
GO

-- Body of 005, plus IsLive after the existing columns.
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

    SELECT CAST(0 AS tinyint) AS Status;

    -- IsLive: running, with a lease renewed within the lease time. What a start would decide at
    -- this moment; a start decides again, under its locks. The lease hash is never returned.
    SELECT TOP (50)
           r.TrainingRunId, r.State, r.StartedAt, r.FinishedAt, u.Username AS StartedBy,
           r.EvaluationVerdict, r.EvaluationWarningCount, r.Seed, r.MaxMissRatePermille,
           r.TrainOkCount, r.TrainDefectCount, r.TestOkCount, r.TestDefectCount,
           r.DurationMs, r.ErrorCode, m.ModelId, m.Version AS ModelVersion,
           CAST(CASE WHEN r.State = 'running' AND r.HeartbeatAt > @LiveSince THEN 1 ELSE 0 END AS bit) AS IsLive
    FROM dbo.TrainingRuns AS r
    JOIN dbo.Users AS u ON u.UserId = r.StartedByUserId
    LEFT JOIN dbo.Models AS m ON m.TrainingRunId = r.TrainingRunId
    WHERE r.ProjectId = @TargetId
    ORDER BY r.TrainingRunId DESC;
END;
GO

-- No new grants: GRANT EXECUTE ON SCHEMA::app TO licenta_app (001) covers the new procedure;
-- dbo.TrainingRuns is reached only through ownership chaining.

INSERT INTO dbo.SchemaVersion (Version, Description) VALUES (6, N'Training lease: one training per project at a time');
GO
