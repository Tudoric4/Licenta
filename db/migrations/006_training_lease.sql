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
        - a caller without the lease token changes nothing and learns nothing: every statement
          that looks at the run requires the run's id, the state 'running' and the lease hash;
        - it updates one column (HeartbeatAt) of one existing row and inserts nothing, so no
          table can grow through it, and it writes no audit row;
        - the most it can do is keep its own run from being closed as abandoned. It cannot
          start, finish or complete a run, read anything, or touch another run;
        - every refusal is the same status (5): an unknown id, a wrong token, a closed run and
          a starter who may no longer train (below) cannot be told apart, so it says nothing
          about which runs exist or about any account.
      The token is 32 random bytes: it cannot be guessed, and the database never stores it.
    - The lease is not a right of its own: it lasts only as long as the right of the account
      that started the run (dbo.TrainingRuns.StartedByUserId). A heartbeat renews only while
      that account is active and has the Admin role: the two conditions on the account that
      every Admin procedure applies through the session (IsActive = 1 in
      internal.tvf_ValidSession, Role = 'Admin' in internal.usp_Session_RequireAdmin and in
      the checks under the locks), without the conditions on the session. So a training
      outlives its session (an expired, idle or revoked session does not stop renewals), but
      not its starter's account: once the starter is deactivated (app.usp_Users_SetActive) or
      is no longer an Admin, the heartbeats are refused, the lease goes stale within the lease
      time, and the next start of another administrator closes the run as abandoned. Without
      this, the application of a deactivated account could hold a project for ever. The
      account is read just before the renewal, not under one lock with it: a renewal that
      slips through while the account is being deactivated extends the lease by one interval.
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
    waiting transactions: it runs three statements, each in its own transaction, and each
    locks a single row found through a primary key (the run's row, to read who started it;
    that account's row in dbo.Users; the run's row again, to renew). No statement waits for a
    lock while it holds another one, and nothing is held from one statement to the next. A
    transaction that holds only the lock everybody may be waiting for, and wants no other, is
    never part of a deadlock. This relies on HeartbeatAt being in no non-clustered index (an
    update of an indexed column would also lock index rows, which the procedures of 005 take
    in the other order: index row first, then the table row). It must stay that way.

    Two things about the locks of 005 that the tests of this migration brought out:
    - The retention delete of usp_TrainingRuns_Start carried a bare FORCESEEK, which a seek on
      the primary key satisfies too; that plan walks old runs of other projects, and with the
      ModelKey range a start holds it deadlocked two projects that pruned at the same time
      (about one test run in six). The hint now names IX_TrainingRuns_Project, so a start
      reads only rows of its own project. What is left is the rare case the header of 005
      describes (each start holding the key range next to the row the other one deletes).
    - usp_TrainingRuns_List read the runs and their models in one statement. It runs without a
      transaction, but under READ COMMITTED such a statement still holds the lock of the run
      row it is at while it looks up that run's model. A completion that had inserted the
      model and then wanted the run row closed the circle, and the reader was the victim
      (error 1205; the header of 005 says a list cannot be part of a deadlock). The list now
      reads in two statements: the runs into a table variable, then the models of those runs.
      The statement that reads dbo.Models holds no lock on any row of dbo.TrainingRuns, so it
      waits holding nothing and cannot be in that circle. The two statements see two moments,
      so a model is attached only to a run the first statement saw as succeeded: a run that
      is completed between the two is listed as it was read, running and without a model.
      usp_TrainingRuns_Complete is not changed.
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
-- that may still be renewed (an unknown id, a wrong token, a run that was closed or abandoned,
-- a run whose starter is no longer an active Admin: not told apart).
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

    -- Three statements, no transaction around them, no project lock (header, "Lock order").
    -- Each one locks the one row it finds through a primary key and waits for nothing else
    -- while it holds that lock, so the procedure cannot be part of a deadlock. The hints keep
    -- that true whatever the statistics say: a row is always reached through its primary key,
    -- never through an index that other projects' rows are in.

    -- 1. The account that started the run this lease belongs to. A caller without the lease
    --    token of a running run gets no further than this.
    DECLARE @StarterId int = NULL;
    SELECT @StarterId = r.StartedByUserId
    FROM dbo.TrainingRuns AS r WITH (FORCESEEK (PK_TrainingRuns (TrainingRunId)))
    WHERE r.TrainingRunId = @RunId AND r.State = 'running' AND r.LeaseHash = @LeaseHash;

    -- 2. May that account still train: is it active, and is it an Admin? The same two
    --    conditions on the account as internal.tvf_ValidSession (IsActive = 1) and the Admin
    --    check of every write procedure (Role = 'Admin'), without the ones on the session: a
    --    training outlives its session, not the right of the account that started it.
    DECLARE @StarterMayTrain bit = 0;
    SELECT @StarterMayTrain = 1
    FROM dbo.Users AS u WITH (FORCESEEK (PK_Users (UserId)))
    WHERE u.UserId = @StarterId AND u.IsActive = 1 AND u.Role = 'Admin';

    -- 3. The renewal. The run is checked again under the lock of this statement: a row that is
    --    no longer running, or has another lease (NULL included), is not changed. (Who started
    --    a run never changes.)
    DECLARE @Renewed int = 0;
    IF @StarterMayTrain = 1
    BEGIN
        UPDATE r
        SET HeartbeatAt = @Now
        FROM dbo.TrainingRuns AS r WITH (FORCESEEK (PK_TrainingRuns (TrainingRunId)))
        WHERE r.TrainingRunId = @RunId AND r.State = 'running' AND r.LeaseHash = @LeaseHash;

        SET @Renewed = @@ROWCOUNT;
    END;

    SELECT CAST(CASE WHEN @Renewed = 1 THEN 0 ELSE 5 END AS tinyint) AS Status;
END;
GO

-- As in 005, plus IsLive after the existing columns, and read in two statements (below).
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
        MaxMissRatePermille    smallint     NOT NULL,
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

-- No new grants: GRANT EXECUTE ON SCHEMA::app TO licenta_app (001) covers the new procedure;
-- dbo.TrainingRuns is reached only through ownership chaining.

INSERT INTO dbo.SchemaVersion (Version, Description) VALUES (6, N'Training lease: one training per project at a time');
GO
