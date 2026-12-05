/*
    Migration 009 - feedback on recorded inspections and re-training from feedback.
    Contract: docs/feedback.md, section "Baza de date (migrarea 009)". Target: SQL Server 2019+
    (Express; no BIT_COUNT). Requires migration 008.

    Runs in the current database. Batches are separated by GO on its own line; the runner
    (db/setup.ps1, test fixtures) executes all batches on one connection inside one
    transaction, so this file contains no BEGIN TRAN / COMMIT of its own. It applies on top of a
    database at version 8 that already holds data: every existing project gets the threshold 50
    (the contract's default); there are no feedback rows and no re-trainings yet. The only change
    to an existing table is the new column dbo.Projects.RetrainThreshold; no existing procedure
    changes.

    What is added:
    - dbo.Projects.RetrainThreshold: confirmed pictures that make a re-training due (0 = never
      automatically). Not part of the dataset stamp (internal.ufn_DatasetStamp is unchanged).
    - dbo.FeedbackItems: one row per inspection the user confirmed (OK / NOK), with what the
      database did with the picture (Outcome) and the re-training that used it.
    - dbo.Retrainings: one row per re-training, with the two confusion matrices compared and the
      decision.
    - internal.ufn_HammingDistance, internal.ufn_TestSetStamp (below).
    - Seven procedures in schema app: usp_Feedback_Add and usp_Retraining_Queue_List (any active
      user), usp_Retraining_SetThreshold, usp_Retraining_Begin, usp_Retraining_Finish,
      usp_Retraining_Complete and usp_Retraining_List (Admin).

    Security model: unchanged from 001-008 (see their headers).
    - The role and the user are never received from the client. usp_Feedback_Add and
      usp_Retraining_Queue_List accept any active user (internal.usp_Session_RequireUser, 007):
      an Operator confirms what he inspected. Everything that starts, closes or decides a
      re-training, or changes the threshold, requires an Admin session
      (internal.usp_Session_RequireAdmin): registering a model and changing the Champion are
      Admin operations (005), and an Operator cannot reach them indirectly either. Write
      procedures check the session again inside their transaction, under their locks.
    - The session token becomes its SHA2_256 hash in the first DECLARE; the parameter appears in
      no other statement and in no function call (SQL Server keeps parameter values in plans).
      Every other parameter is copied into a local too; no statement uses a parameter.
    - No dynamic SQL. No OPTION (RECOMPILE). No procedure runs inside a caller's transaction
      (THROW 50002), as in 002. Each procedure sets READ COMMITTED for itself (as in 007) and
      XACT_ABORT ON: any error inside a transaction rolls all of it back.
    - No new grant: the procedures are in schema app (GRANT EXECUTE ON SCHEMA::app TO
      licenta_app, 001); the new tables and the new functions in schema internal get no grant
      and are reached only through ownership chaining.
    - Bounded growth. dbo.FeedbackItems gets rows only from usp_Feedback_Add, with a valid
      session, at most one per inspection (unique InspectionId, and the inspection must exist),
      and keeps the newest 10 000 rows per project (the same call deletes older ones).
      dbo.Retrainings gets rows only from usp_Retraining_Begin, with an Admin session, and keeps
      the newest 50 per project. The images a feedback adds are bounded by the project's limit
      of 20 000 images (status 5).

    What the database guarantees (docs/feedback.md, "Ce garantează baza și ce nu"):
    - A picture from feedback is in the training part: usp_Feedback_Add writes Split = 'train'
      itself, and CK_Images_FeedbackIsTrain (003) holds for any writer. It is refused (Outcome 3,
      nothing added to the dataset) when its perceptual hash is at most 5 bits from the hash of a
      test picture of the project, and joins a near-duplicate group only on the training side
      (the nearest training picture's group), so dbo.ImageGroupSplits (003) is never violated.
    - A feedback belongs to a real inspection, once: the inspection is read under the project
      lock, and FeedbackItems.InspectionId is unique. PredictedDefect and ModelVersion are copied
      from the inspection, never received.
    - The two matrices compared by usp_Retraining_Complete cover the same test set: the
      Challenger's comes from dbo.Models (counted by the database when its run started), the
      test set must not have changed since the re-training began (internal.ufn_TestSetStamp,
      5 test_set_changed), and the Champion's must add up to those counts (2, checked after the
      conflicts: a changed test set is answered test_set_changed, not 2). Not guarded: a test
      label changed and changed back between the two measurements (same stamp, same counts). The rule is applied
      here and is also a CHECK constraint of dbo.Retrainings (CK_Retrainings_Decision), so no row
      can record a decision that contradicts its numbers.
    - The promotion is one transaction: the re-training row becomes 'done', the old Champion
      'archived', the Challenger 'champion', and the archived models beyond the newest 3 are
      deleted, or nothing at all (XACT_ABORT ON, TRY / CATCH with ROLLBACK).
    - The database cannot check that the predictions, the perceptual hash, the file hash or the
      mask are honest: they come from the client.

    Perceptual hash distance (internal.ufn_HammingDistance). The number of differing bits of two
    64-bit values stored as signed bigint (dbo.Images.PerceptualHash). SQL Server 2019 has no
    BIT_COUNT, so the XOR is split into two unsigned 32-bit halves held in bigint, and each half
    is counted with the classic parallel bit count (SWAR). Every intermediate value is
    non-negative and below 2^56, so no step overflows and "/ 2^k" is an exact right shift. The
    high half is (X - low) / 2^32, an exact division (X - low has its low 32 bits clear), then
    masked to 32 bits; this is also right for a negative X.

    Test set stamp (internal.ufn_TestSetStamp). SHA-256 over a canonical text built as in
    internal.ufn_DatasetStamp (004): a version tag, the project id, the number of test pictures
    and, for each, ImageId and Label, by ImageId. Every value is an integer converted with
    CONVERT(varchar) or a code of a closed list, fields are separated by characters no value can
    contain, and the list is preceded by its length. It changes exactly when the set of test
    pictures or the label of one of them changes. NULL for a project that does not exist.

    Check order (docs/feedback.md): authorization (1), input (2), not found (4), archived (6),
    duplicate (3), conflict (5), a live training run (7).

    Lock order and why the procedures cannot deadlock.
    - The rule of 003-007 holds: every procedure here that writes, and every one that computes
      the test set stamp, first takes the update lock (UPDLOCK, HOLDLOCK) on the project's row in
      dbo.Projects, held to the end, and only then reads or writes other rows. Procedures that
      start from an inspection or a re-training read its ProjectId first without a lock (it never
      changes), then lock the project row and read the row again under the lock. So all writes
      of one project's feedback, re-trainings, images, runs and models are serialized on that
      row: two feedbacks of one inspection (the second sees the first and answers 3), a feedback
      and a Begin (the pending count and the rows Begin consumes are the same), a Complete and a
      training completion or a Champion change (the Champion compared is the Champion committed).
    - Every statement inside a transaction that finds rows by ProjectId carries FORCESEEK on an
      index that starts with ProjectId (named where a seek on the primary key would also
      satisfy a bare hint), so a transaction reads only rows of its own project; the reason is
      the one given in the header of 005. The few exceptions are single keys or key ranges that
      do not belong to one project: the FileKey of the new image (UQ_Images_FileKey) and the
      MaskKey of its mask (UQ_Annotations_MaskKey), locked with UPDLOCK, HOLDLOCK after the
      project row exactly as usp_Images_Add and usp_Annotations_Save do (a collision answers 2,
      never a unique-key error); the inspection, read through its primary key; and, in
      usp_Retraining_Complete, the model the client names, read through its primary key, which
      may belong to another project (then the answer is 5 challenger_invalid). A transaction of
      another project holds a lock on such a row only while it holds its own project's row, and
      it never waits for this project's row, so these waits cannot close a circle.
    - A scan of a project's range in an index ordered by ProjectId may read the first key after
      it, which belongs to a higher ProjectId; such waits always go from a project to a higher
      one and cannot close a circle (header of 007).
    - The two list procedures run no transaction, and each of their statements reads one table
      (or a table variable and one table), so none holds a lock while it waits for another.
    - The cascade of FK_FeedbackItems_Images (ON DELETE SET NULL) runs inside usp_Images_Delete,
      which holds the project's row: it changes feedback rows of that project only, found through
      IX_FeedbackItems_Image.
*/

IF OBJECT_ID(N'dbo.SchemaVersion', N'U') IS NULL
    THROW 50000, N'Migration 009 requires migration 008, which has not been applied to this database.', 1;
IF NOT EXISTS (SELECT 1 FROM dbo.SchemaVersion WHERE Version = 8)
    THROW 50000, N'Migration 009 requires migration 008, which has not been applied to this database.', 1;
IF EXISTS (SELECT 1 FROM dbo.SchemaVersion WHERE Version >= 9)
    THROW 50000, N'Migration 009 has already been applied to this database.', 1;
GO

/* ------------------------------------------------------------------------------------------
   Tables
------------------------------------------------------------------------------------------ */

ALTER TABLE dbo.Projects ADD
    RetrainThreshold int NOT NULL
        CONSTRAINT DF_Projects_RetrainThreshold DEFAULT (50)
        CONSTRAINT CK_Projects_RetrainThreshold CHECK (RetrainThreshold BETWEEN 0 AND 10000);
GO

CREATE TABLE dbo.FeedbackItems
(
    FeedbackId      bigint       NOT NULL IDENTITY(1, 1) CONSTRAINT PK_FeedbackItems PRIMARY KEY,
    ProjectId       int          NOT NULL CONSTRAINT FK_FeedbackItems_Projects REFERENCES dbo.Projects (ProjectId),
    -- No foreign key: old inspections are deleted by the retention of 007, the feedback stays.
    InspectionId    bigint       NOT NULL CONSTRAINT CK_FeedbackItems_InspectionId CHECK (InspectionId > 0),
    -- What the user says the product is. DATALENGTH = LEN rejects trailing spaces.
    Label           varchar(6)   COLLATE Latin1_General_100_BIN2 NOT NULL
                                 CONSTRAINT CK_FeedbackItems_Label CHECK (Label IN ('ok', 'defect') AND DATALENGTH(Label) = LEN(Label)),
    -- Copied by usp_Feedback_Add from the inspection.
    PredictedDefect bit          NOT NULL,
    ModelVersion    int          NOT NULL CONSTRAINT CK_FeedbackItems_ModelVersion CHECK (ModelVersion >= 1),
    -- 1 = the picture entered the training part; 2 = not added, same content; 3 = not added,
    -- nearly identical to a test picture.
    Outcome         tinyint      NOT NULL CONSTRAINT CK_FeedbackItems_Outcome CHECK (Outcome IN (1, 2, 3)),
    -- The image created; set to NULL when an Admin deletes it from the dataset.
    ImageId         bigint       NULL CONSTRAINT FK_FeedbackItems_Images REFERENCES dbo.Images (ImageId) ON DELETE SET NULL,
    -- The re-training that used it; NULL = pending. No foreign key: re-trainings are pruned
    -- (the newest 50 are kept) and a used picture must not become pending again.
    RetrainingId    bigint       NULL CONSTRAINT CK_FeedbackItems_RetrainingId CHECK (RetrainingId > 0),
    UserId          int          NOT NULL CONSTRAINT FK_FeedbackItems_Users REFERENCES dbo.Users (UserId),
    CreatedAt       datetime2(3) NOT NULL,
    CONSTRAINT UQ_FeedbackItems_Inspection UNIQUE (InspectionId),
    -- An image only for a picture that was added (it may be deleted later: NULL).
    CONSTRAINT CK_FeedbackItems_Image CHECK (Outcome = 1 OR ImageId IS NULL),
    -- Only a picture that was added can be used by a re-training.
    CONSTRAINT CK_FeedbackItems_Used CHECK (Outcome = 1 OR RetrainingId IS NULL)
);
GO
-- The feedback of a project, newest first: the retention delete and the pending count (covered).
CREATE INDEX IX_FeedbackItems_Project ON dbo.FeedbackItems (ProjectId, FeedbackId DESC) INCLUDE (Outcome, ImageId, RetrainingId);
GO
-- For the cascade of FK_FeedbackItems_Images when an image is deleted.
CREATE INDEX IX_FeedbackItems_Image ON dbo.FeedbackItems (ImageId);
GO

CREATE TABLE dbo.Retrainings
(
    RetrainingId             bigint        NOT NULL IDENTITY(1, 1) CONSTRAINT PK_Retrainings PRIMARY KEY,
    ProjectId                int           NOT NULL CONSTRAINT FK_Retrainings_Projects REFERENCES dbo.Projects (ProjectId),
    State                    varchar(9)    COLLATE Latin1_General_100_BIN2 NOT NULL
                                           CONSTRAINT CK_Retrainings_State CHECK (
                                               State IN ('running', 'done', 'failed', 'cancelled', 'abandoned')
                                               AND DATALENGTH(State) = LEN(State)),
    -- 1 = automatic (the threshold), 2 = asked for by an Admin. A reserved word: always bracketed.
    [Trigger]                tinyint       NOT NULL CONSTRAINT CK_Retrainings_Trigger CHECK ([Trigger] IN (1, 2)),
    FeedbackCount            int           NOT NULL CONSTRAINT CK_Retrainings_FeedbackCount CHECK (FeedbackCount >= 0),
    -- internal.ufn_TestSetStamp at the start, under the project lock.
    TestStamp                binary(32)    NOT NULL,
    -- The Champion at the start. No foreign key: the model may be pruned later.
    ChampionModelId          bigint        NOT NULL CONSTRAINT CK_Retrainings_ChampionModelId CHECK (ChampionModelId > 0),
    ChampionVersion          int           NOT NULL CONSTRAINT CK_Retrainings_ChampionVersion CHECK (ChampionVersion >= 1),
    -- Everything below is set exactly when the re-training is done (CK_Retrainings_Done).
    ChallengerModelId        bigint        NULL CONSTRAINT CK_Retrainings_ChallengerModelId CHECK (ChallengerModelId > 0),
    ChallengerVersion        int           NULL CONSTRAINT CK_Retrainings_ChallengerVersion CHECK (ChallengerVersion >= 1),
    -- The Challenger's test counts (counted by the database when its run started).
    TestOkCount              int           NULL CONSTRAINT CK_Retrainings_TestOkCount CHECK (TestOkCount >= 0),
    TestDefectCount          int           NULL CONSTRAINT CK_Retrainings_TestDefectCount CHECK (TestDefectCount >= 0),
    -- The Champion measured again on the current test set.
    ChampionTruePositives    int           NULL CONSTRAINT CK_Retrainings_ChampionTruePositives CHECK (ChampionTruePositives >= 0),
    ChampionFalseNegatives   int           NULL CONSTRAINT CK_Retrainings_ChampionFalseNegatives CHECK (ChampionFalseNegatives >= 0),
    ChampionFalsePositives   int           NULL CONSTRAINT CK_Retrainings_ChampionFalsePositives CHECK (ChampionFalsePositives >= 0),
    ChampionTrueNegatives    int           NULL CONSTRAINT CK_Retrainings_ChampionTrueNegatives CHECK (ChampionTrueNegatives >= 0),
    -- Copied by the database from dbo.Models.
    ChallengerTruePositives  int           NULL CONSTRAINT CK_Retrainings_ChallengerTruePositives CHECK (ChallengerTruePositives >= 0),
    ChallengerFalseNegatives int           NULL CONSTRAINT CK_Retrainings_ChallengerFalseNegatives CHECK (ChallengerFalseNegatives >= 0),
    ChallengerFalsePositives int           NULL CONSTRAINT CK_Retrainings_ChallengerFalsePositives CHECK (ChallengerFalsePositives >= 0),
    ChallengerTrueNegatives  int           NULL CONSTRAINT CK_Retrainings_ChallengerTrueNegatives CHECK (ChallengerTrueNegatives >= 0),
    -- NULL also for a done re-training whose Champion AUROC could not be measured.
    ChampionAurocPermyriad   smallint      NULL CONSTRAINT CK_Retrainings_ChampionAurocPermyriad CHECK (ChampionAurocPermyriad BETWEEN 0 AND 10000),
    -- JSON, at most 262144 UTF-16 code units (the unit of .NET string.Length).
    ChampionReport           nvarchar(max) NULL
                                           CONSTRAINT CK_Retrainings_ChampionReport CHECK (DATALENGTH(ChampionReport) <= 524288 AND ISJSON(ChampionReport) = 1),
    Decision                 varchar(8)    COLLATE Latin1_General_100_BIN2 NULL
                                           CONSTRAINT CK_Retrainings_DecisionValue CHECK (
                                               Decision IN ('promoted', 'kept') AND DATALENGTH(Decision) = LEN(Decision)),
    -- A stable code: 1-40 characters among lower-case ASCII letters, digits and '_'. No free text.
    ReasonCode               varchar(40)   COLLATE Latin1_General_100_BIN2 NULL
                                           CONSTRAINT CK_Retrainings_ReasonCodeFormat CHECK (
                                               DATALENGTH(ReasonCode) BETWEEN 1 AND 40
                                               AND ReasonCode NOT LIKE '%[^a-z0-9_]%'),
    StartedByUserId          int           NOT NULL CONSTRAINT FK_Retrainings_StartedBy REFERENCES dbo.Users (UserId),
    StartedAt                datetime2(3)  NOT NULL,
    FinishedAt               datetime2(3)  NULL,
    -- FinishedAt is NULL exactly while the re-training is running.
    CONSTRAINT CK_Retrainings_Finished CHECK (
        (State = 'running' AND FinishedAt IS NULL) OR (State <> 'running' AND FinishedAt IS NOT NULL)),
    -- The comparison exactly for a done re-training (the AUROC may be NULL).
    CONSTRAINT CK_Retrainings_Done CHECK (
        (State = 'done'
         AND ChallengerModelId IS NOT NULL AND ChallengerVersion IS NOT NULL
         AND TestOkCount IS NOT NULL AND TestDefectCount IS NOT NULL
         AND ChampionTruePositives IS NOT NULL AND ChampionFalseNegatives IS NOT NULL
         AND ChampionFalsePositives IS NOT NULL AND ChampionTrueNegatives IS NOT NULL
         AND ChallengerTruePositives IS NOT NULL AND ChallengerFalseNegatives IS NOT NULL
         AND ChallengerFalsePositives IS NOT NULL AND ChallengerTrueNegatives IS NOT NULL
         AND ChampionReport IS NOT NULL AND Decision IS NOT NULL)
        OR (State <> 'done'
         AND ChallengerModelId IS NULL AND ChallengerVersion IS NULL
         AND TestOkCount IS NULL AND TestDefectCount IS NULL
         AND ChampionTruePositives IS NULL AND ChampionFalseNegatives IS NULL
         AND ChampionFalsePositives IS NULL AND ChampionTrueNegatives IS NULL
         AND ChallengerTruePositives IS NULL AND ChallengerFalseNegatives IS NULL
         AND ChallengerFalsePositives IS NULL AND ChallengerTrueNegatives IS NULL
         AND ChampionAurocPermyriad IS NULL AND ChampionReport IS NULL AND Decision IS NULL)),
    -- Two different models were compared.
    CONSTRAINT CK_Retrainings_TwoModels CHECK (ChallengerModelId <> ChampionModelId),
    -- Both matrices cover the same test set exactly. bigint: no overflow.
    CONSTRAINT CK_Retrainings_Confusion CHECK (
        CAST(ChampionTruePositives AS bigint) + ChampionFalseNegatives = TestDefectCount
        AND CAST(ChampionFalsePositives AS bigint) + ChampionTrueNegatives = TestOkCount
        AND CAST(ChallengerTruePositives AS bigint) + ChallengerFalseNegatives = TestDefectCount
        AND CAST(ChallengerFalsePositives AS bigint) + ChallengerTrueNegatives = TestOkCount),
    -- The promotion rule (docs/feedback.md): promoted exactly when the Challenger misses no more
    -- defects and classifies strictly more test pictures correctly; otherwise kept, with the reason.
    CONSTRAINT CK_Retrainings_Decision CHECK (
        Decision IS NULL
        OR (Decision = 'promoted' AND ReasonCode IS NULL
            AND ChallengerFalseNegatives <= ChampionFalseNegatives
            AND CAST(ChallengerTruePositives AS bigint) + ChallengerTrueNegatives > CAST(ChampionTruePositives AS bigint) + ChampionTrueNegatives)
        OR (Decision = 'kept' AND ReasonCode = 'more_missed_defects'
            AND ChallengerFalseNegatives > ChampionFalseNegatives)
        OR (Decision = 'kept' AND ReasonCode = 'not_better'
            AND ChallengerFalseNegatives <= ChampionFalseNegatives
            AND CAST(ChallengerTruePositives AS bigint) + ChallengerTrueNegatives <= CAST(ChampionTruePositives AS bigint) + ChampionTrueNegatives)),
    -- A reason code for a failed re-training (the application's code) and for a kept decision
    -- (CK_Retrainings_Decision); none for running, cancelled and abandoned ones.
    CONSTRAINT CK_Retrainings_ReasonCode CHECK (
        (State = 'failed' AND ReasonCode IS NOT NULL)
        OR State = 'done'
        OR (State IN ('running', 'cancelled', 'abandoned') AND ReasonCode IS NULL))
);
GO
-- The history of a project, newest first: one seek; also the retention delete.
CREATE INDEX IX_Retrainings_Project ON dbo.Retrainings (ProjectId, RetrainingId DESC);
GO
-- At most one running re-training per project.
CREATE UNIQUE INDEX UQ_Retrainings_Running ON dbo.Retrainings (ProjectId) WHERE State = 'running';
GO

/* ------------------------------------------------------------------------------------------
   internal: perceptual hash distance and the test set stamp
------------------------------------------------------------------------------------------ */

-- The number of bits in which two 64-bit perceptual hashes differ (0-64); NULL if either is
-- NULL. Works on SQL Server 2019 (no BIT_COUNT): see the header. Expression-only: no query.
CREATE FUNCTION internal.ufn_HammingDistance (@A bigint, @B bigint)
RETURNS int
WITH SCHEMABINDING
AS
BEGIN
    IF @A IS NULL OR @B IS NULL
        RETURN NULL;

    DECLARE @X bigint = @A ^ @B;

    -- bigint constants: a literal above 2^31 would be numeric, which '&' does not accept.
    DECLARE @Mask32 bigint = CAST(4294967295 AS bigint);    -- 2^32 - 1
    DECLARE @Shift32 bigint = CAST(4294967296 AS bigint);   -- 2^32

    -- Two unsigned 32-bit halves, each held in a non-negative bigint.
    DECLARE @Low bigint = @X & @Mask32;
    DECLARE @High bigint = ((@X - @Low) / @Shift32) & @Mask32;

    -- Parallel bit count of each half: pairs, nibbles, bytes, then the sum of the four bytes.
    SET @Low = @Low - ((@Low / 2) & 1431655765);                     -- 0x55555555
    SET @Low = (@Low & 858993459) + ((@Low / 4) & 858993459);       -- 0x33333333
    SET @Low = (@Low + @Low / 16) & 252645135;                      -- 0x0F0F0F0F
    SET @Low = ((@Low * 16843009) / 16777216) & 255;                -- * 0x01010101, >> 24

    SET @High = @High - ((@High / 2) & 1431655765);
    SET @High = (@High & 858993459) + ((@High / 4) & 858993459);
    SET @High = (@High + @High / 16) & 252645135;
    SET @High = ((@High * 16843009) / 16777216) & 255;

    RETURN CAST(@Low + @High AS int);
END;
GO

-- SHA-256 of the canonical description of a project's test set (ImageId and Label of every
-- test picture, by ImageId; see the header). NULL for a project that does not exist.
-- Built like internal.ufn_DatasetStamp (004): varchar(max) throughout, INLINE = OFF. Callers
-- hold the update lock on the project's row, so the reads below see one committed state.
CREATE FUNCTION internal.ufn_TestSetStamp (@ProjectId int)
RETURNS binary(32)
WITH SCHEMABINDING, INLINE = OFF
AS
BEGIN
    DECLARE @Id int = @ProjectId;
    DECLARE @Found bit = 0;

    SELECT @Found = 1 FROM dbo.Projects AS p WHERE p.ProjectId = @Id;
    IF @Found = 0
        RETURN NULL;

    -- Label is a code from a closed list (CK_Images_Label).
    DECLARE @Images varchar(max), @ImageCount int;
    SELECT @ImageCount = COUNT(*),
           @Images = STRING_AGG(CAST(CONCAT(CONVERT(varchar(20), i.ImageId), ',',
                                            CASE i.Label WHEN 'ok' THEN 'ok' WHEN 'defect' THEN 'defect' ELSE '?' END) AS varchar(max)), ';')
                     WITHIN GROUP (ORDER BY i.ImageId)
    FROM dbo.Images AS i WITH (FORCESEEK)
    WHERE i.ProjectId = @Id AND i.Split = 'test';

    DECLARE @Text varchar(max) = CONCAT(
        CAST('licenta-test-set-stamp-v1' AS varchar(max)),
        '|P', CONVERT(varchar(11), @Id),
        '|I', CONVERT(varchar(11), @ImageCount), ':', ISNULL(@Images, ''),
        '|end');

    RETURN CAST(HASHBYTES('SHA2_256', @Text) AS binary(32));
END;
GO

/* ------------------------------------------------------------------------------------------
   app: feedback (any active user)
------------------------------------------------------------------------------------------ */

-- Records what the user says about a recorded inspection and, when it may, copies the picture
-- into the training part of the dataset (docs/feedback.md). One row: Status, FeedbackId, Outcome,
-- ImageId, PendingCount, RetrainThreshold (all but Status NULL unless Status is 0; ImageId NULL
-- unless Outcome is 1).
CREATE PROCEDURE app.usp_Feedback_Add
    @SessionToken   binary(32),
    @InspectionId   bigint,
    @Label          varchar(7),      -- one longer than the column (header of 003)
    @FileKey        uniqueidentifier,
    @Sha256         binary(32),
    @PerceptualHash bigint,
    @FileSize       bigint,
    @MaskKey        uniqueidentifier,
    @MaskSha256     binary(32),
    @DefectPixels   int
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    SET TRANSACTION ISOLATION LEVEL READ COMMITTED;

    -- Never inside a caller's transaction (see the header of 002).
    SET IMPLICIT_TRANSACTIONS OFF;
    IF @@TRANCOUNT > 0
        THROW 50002, N'This procedure cannot be called inside a transaction.', 1;

    -- Parameters -> locals. No statement below uses a parameter.
    DECLARE @TokenHash binary(32) = CAST(HASHBYTES('SHA2_256', @SessionToken) AS binary(32));
    DECLARE @TargetInspectionId bigint = @InspectionId;
    DECLARE @NewLabel varchar(7) = @Label;
    DECLARE @NewFileKey uniqueidentifier = @FileKey;
    DECLARE @NewSha256 binary(32) = @Sha256;
    DECLARE @NewPerceptualHash bigint = @PerceptualHash;
    DECLARE @NewFileSize bigint = @FileSize;
    DECLARE @NewMaskKey uniqueidentifier = @MaskKey;
    DECLARE @NewMaskSha256 binary(32) = @MaskSha256;
    DECLARE @NewDefectPixels int = @DefectPixels;

    DECLARE @Now datetime2(3) = SYSUTCDATETIME();

    DECLARE @ActorId int;
    EXEC internal.usp_Session_RequireUser @TokenHash, @Now, @ActorId OUTPUT;

    IF @ActorId IS NULL
    BEGIN
        SELECT CAST(1 AS tinyint) AS Status, CAST(NULL AS bigint) AS FeedbackId, CAST(NULL AS tinyint) AS Outcome,
               CAST(NULL AS bigint) AS ImageId, CAST(NULL AS int) AS PendingCount, CAST(NULL AS int) AS RetrainThreshold;
        RETURN;
    END;

    -- The mask: all three values or none.
    DECLARE @HasMask bit = CASE
        WHEN @NewMaskKey IS NOT NULL AND @NewMaskSha256 IS NOT NULL AND @NewDefectPixels IS NOT NULL THEN 1
        WHEN @NewMaskKey IS NULL AND @NewMaskSha256 IS NULL AND @NewDefectPixels IS NULL THEN 0
        ELSE NULL END;

    -- Exact values only: binary comparison, and DATALENGTH = LEN rejects trailing spaces.
    IF @TargetInspectionId IS NULL
       OR @NewLabel IS NULL OR @NewLabel COLLATE Latin1_General_100_BIN2 NOT IN ('ok', 'defect')
       OR DATALENGTH(@NewLabel) <> LEN(@NewLabel)
       OR @NewFileKey IS NULL OR @NewFileKey = '00000000-0000-0000-0000-000000000000'
       OR @NewSha256 IS NULL
       OR @NewPerceptualHash IS NULL
       OR @NewFileSize IS NULL OR @NewFileSize NOT BETWEEN 1 AND 8388608
       OR @HasMask IS NULL
       OR (@HasMask = 1 AND (@NewLabel COLLATE Latin1_General_100_BIN2 = 'ok'
                             OR @NewDefectPixels NOT BETWEEN 1 AND 262144
                             OR @NewMaskKey = '00000000-0000-0000-0000-000000000000'))
    BEGIN
        SELECT CAST(2 AS tinyint) AS Status, CAST(NULL AS bigint) AS FeedbackId, CAST(NULL AS tinyint) AS Outcome,
               CAST(NULL AS bigint) AS ImageId, CAST(NULL AS int) AS PendingCount, CAST(NULL AS int) AS RetrainThreshold;
        RETURN;
    END;

    DECLARE @Label6 varchar(6) = CAST(@NewLabel AS varchar(6));

    -- The project of the inspection, without a lock (it never changes): the project row is
    -- locked first. NULL when there is no such inspection (answered 4 below, after the checks
    -- that come before it).
    DECLARE @TargetId int;
    SELECT @TargetId = ProjectId FROM dbo.Inspections WHERE InspectionId = @TargetInspectionId;

    DECLARE @Status tinyint, @StillValid bit = 0, @ProjectFound bit = 0, @Archived bit, @Threshold int = NULL,
            @FileKeyUsed bit = 0, @MaskKeyUsed bit = 0, @InspectionFound bit = 0, @PredictedDefect bit,
            @ModelVersion int, @InspectionName nvarchar(260), @Duplicate bit = 0, @ImageCount int = 0,
            @Outcome tinyint = NULL, @SameContent bit = 0, @NearTest bit = 0, @NearGroup uniqueidentifier = NULL,
            @GroupSize int = 0, @GroupKey uniqueidentifier, @ImageName nvarchar(150), @ImageId bigint = NULL,
            @FeedbackId bigint = NULL, @Boundary bigint = NULL, @Pending int = NULL;

    BEGIN TRY
        BEGIN TRANSACTION;

        -- Lock order (header): the project row first, held to the end.
        IF @TargetId IS NOT NULL
            SELECT @ProjectFound = 1, @Archived = IsArchived, @Threshold = RetrainThreshold
            FROM dbo.Projects WITH (UPDLOCK, HOLDLOCK)
            WHERE ProjectId = @TargetId;

        -- FileKey and MaskKey are unique across projects: their key ranges are locked too, after
        -- the project, as in usp_Images_Add and usp_Annotations_Save.
        SELECT @FileKeyUsed = 1 FROM dbo.Images WITH (UPDLOCK, HOLDLOCK) WHERE FileKey = @NewFileKey;
        IF @HasMask = 1
            SELECT @MaskKeyUsed = 1 FROM dbo.Annotations WITH (UPDLOCK, HOLDLOCK) WHERE MaskKey = @NewMaskKey;

        -- The session again, under the lock: it may have been revoked or its user deactivated.
        SELECT @StillValid = 1
        FROM internal.tvf_ValidSession(@TokenHash, @Now)
        WHERE UserId = @ActorId;

        -- The inspection again, under the project lock (the retention of 007 may have deleted it).
        IF @ProjectFound = 1
            SELECT @InspectionFound = 1, @PredictedDefect = i.IsDefect, @ModelVersion = i.ModelVersion, @InspectionName = i.OriginalName
            FROM dbo.Inspections AS i WITH (FORCESEEK (PK_Inspections (InspectionId)))
            WHERE i.InspectionId = @TargetInspectionId AND i.ProjectId = @TargetId;

        IF @StillValid = 0
            SET @Status = 1;
        ELSE IF @FileKeyUsed = 1 OR @MaskKeyUsed = 1
            SET @Status = 2;   -- the client generates random keys: a collision is not a normal case
        ELSE IF @InspectionFound = 0
            SET @Status = 4;
        ELSE IF @Archived = 1
            SET @Status = 6;
        ELSE
        BEGIN
            -- One feedback per inspection. Every feedback of this inspection waits for the
            -- project row, so this check cannot be overtaken.
            SELECT @Duplicate = 1
            FROM dbo.FeedbackItems AS f WITH (FORCESEEK (UQ_FeedbackItems_Inspection (InspectionId)))
            WHERE f.InspectionId = @TargetInspectionId;

            SELECT @ImageCount = COUNT(*)
            FROM dbo.Images AS i WITH (FORCESEEK (CX_Images_Project_Image (ProjectId)))
            WHERE i.ProjectId = @TargetId;

            IF @Duplicate = 1
                SET @Status = 3;
            ELSE IF @ImageCount >= 20000   -- the image limit of a training run
                SET @Status = 5;
            ELSE
            BEGIN
                SELECT @SameContent = 1
                FROM dbo.Images AS i WITH (FORCESEEK (UQ_Images_Project_Sha256 (ProjectId, Sha256)))
                WHERE i.ProjectId = @TargetId AND i.Sha256 = @NewSha256;

                IF @SameContent = 0
                    SELECT @NearTest = 1 WHERE EXISTS (
                        SELECT 1
                        FROM dbo.Images AS i WITH (FORCESEEK (CX_Images_Project_Image (ProjectId)))
                        WHERE i.ProjectId = @TargetId AND i.Split = 'test'
                          AND internal.ufn_HammingDistance(i.PerceptualHash, @NewPerceptualHash) <= 5);

                IF @SameContent = 1
                    SET @Outcome = 2;
                ELSE IF @NearTest = 1
                    SET @Outcome = 3;
                ELSE
                BEGIN
                    SET @Outcome = 1;

                    -- The group of the nearest training picture at distance <= 5, if that group
                    -- has room (fewer than 8 pictures); otherwise a group of its own.
                    SELECT TOP (1) @NearGroup = n.GroupKey
                    FROM (SELECT i.GroupKey, i.ImageId, internal.ufn_HammingDistance(i.PerceptualHash, @NewPerceptualHash) AS Distance
                          FROM dbo.Images AS i WITH (FORCESEEK (CX_Images_Project_Image (ProjectId)))
                          WHERE i.ProjectId = @TargetId AND i.Split = 'train') AS n
                    WHERE n.Distance <= 5
                    ORDER BY n.Distance, n.ImageId;

                    IF @NearGroup IS NOT NULL
                        SELECT @GroupSize = COUNT(*)
                        FROM dbo.Images AS i WITH (FORCESEEK (IX_Images_Project_Group (ProjectId, GroupKey)))
                        WHERE i.ProjectId = @TargetId AND i.GroupKey = @NearGroup;

                    SET @GroupKey = CASE WHEN @NearGroup IS NOT NULL AND @GroupSize < 8 THEN @NearGroup ELSE NEWID() END;

                    -- The inspection's file name if it fits the column, else a name of its own.
                    SET @ImageName = CASE
                        WHEN internal.ufn_IsValidText(@InspectionName, 150, 0) = 1 THEN CAST(@InspectionName AS nvarchar(150))
                        ELSE CONCAT(N'feedback-', CONVERT(nvarchar(20), @TargetInspectionId), N'.png') END;

                    -- Split is written here, always 'train' (also CK_Images_FeedbackIsTrain).
                    INSERT INTO dbo.Images (ProjectId, FileKey, Format, OriginalName, Label, Source, Split,
                                            Sha256, PerceptualHash, GroupKey, Width, Height, FileSize,
                                            CreatedByUserId, CreatedAt)
                    VALUES (@TargetId, @NewFileKey, 'png', @ImageName, @Label6, 'feedback', 'train',
                            @NewSha256, @NewPerceptualHash, @GroupKey, 512, 512, @NewFileSize,
                            @ActorId, @Now);
                    SET @ImageId = CAST(SCOPE_IDENTITY() AS bigint);

                    IF @HasMask = 1
                        INSERT INTO dbo.Annotations (ImageId, MaskKey, MaskSha256, DefectPixels, UpdatedByUserId, UpdatedAt)
                        VALUES (@ImageId, @NewMaskKey, @NewMaskSha256, @NewDefectPixels, @ActorId, @Now);
                END;

                INSERT INTO dbo.FeedbackItems (ProjectId, InspectionId, Label, PredictedDefect, ModelVersion, Outcome,
                                               ImageId, RetrainingId, UserId, CreatedAt)
                VALUES (@TargetId, @TargetInspectionId, @Label6, @PredictedDefect, @ModelVersion, @Outcome,
                        @ImageId, NULL, @ActorId, @Now);
                SET @FeedbackId = CAST(SCOPE_IDENTITY() AS bigint);

                -- Retention: the newest 10 000 feedback rows of the project are kept. The boundary
                -- is the 10 000th newest; NULL while the project has fewer.
                SET @Boundary = (SELECT k.FeedbackId
                                 FROM dbo.FeedbackItems AS k WITH (FORCESEEK (IX_FeedbackItems_Project (ProjectId)))
                                 WHERE k.ProjectId = @TargetId
                                 ORDER BY k.FeedbackId DESC
                                 OFFSET 9999 ROWS FETCH NEXT 1 ROWS ONLY);

                IF @Boundary IS NOT NULL
                    DELETE f
                    FROM dbo.FeedbackItems AS f WITH (FORCESEEK (IX_FeedbackItems_Project (ProjectId, FeedbackId)))
                    WHERE f.ProjectId = @TargetId AND f.FeedbackId < @Boundary;

                SELECT @Pending = COUNT(*)
                FROM dbo.FeedbackItems AS f WITH (FORCESEEK (IX_FeedbackItems_Project (ProjectId)))
                WHERE f.ProjectId = @TargetId AND f.Outcome = 1 AND f.ImageId IS NOT NULL AND f.RetrainingId IS NULL;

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
        SELECT @Status AS Status, CAST(NULL AS bigint) AS FeedbackId, CAST(NULL AS tinyint) AS Outcome,
               CAST(NULL AS bigint) AS ImageId, CAST(NULL AS int) AS PendingCount, CAST(NULL AS int) AS RetrainThreshold;
        RETURN;
    END;

    SELECT @Status AS Status, @FeedbackId AS FeedbackId, @Outcome AS Outcome, @ImageId AS ImageId,
           @Pending AS PendingCount, @Threshold AS RetrainThreshold;
END;
GO

-- The feedback queue: 0 and one row per project that is not archived and has a Champion, by
-- name (ProjectId, Name, RetrainThreshold, PendingCount, IsDue); 1 no valid session.
CREATE PROCEDURE app.usp_Retraining_Queue_List
    @SessionToken binary(32)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    SET TRANSACTION ISOLATION LEVEL READ COMMITTED;

    -- Never inside a caller's transaction (see the header of 002).
    SET IMPLICIT_TRANSACTIONS OFF;
    IF @@TRANCOUNT > 0
        THROW 50002, N'This procedure cannot be called inside a transaction.', 1;

    -- Parameters -> locals. No statement below uses a parameter.
    DECLARE @TokenHash binary(32) = CAST(HASHBYTES('SHA2_256', @SessionToken) AS binary(32));

    DECLARE @Now datetime2(3) = SYSUTCDATETIME();

    -- The lease time of 006: a running run whose lease was renewed in the last 60 seconds is live.
    DECLARE @LiveSince datetime2(3) = DATEADD(second, -60, @Now);

    DECLARE @ActorId int;
    EXEC internal.usp_Session_RequireUser @TokenHash, @Now, @ActorId OUTPUT;

    IF @ActorId IS NULL
    BEGIN
        SELECT CAST(1 AS tinyint) AS Status;
        RETURN;
    END;

    -- No transaction; each statement reads one table (header), so none holds a lock of one
    -- table while it waits for a row of another. The statements see successive moments; IsDue is
    -- what a Begin would decide now, and a Begin decides again, under its locks.
    DECLARE @Projects TABLE (
        ProjectId        int           NOT NULL PRIMARY KEY,
        Name             nvarchar(100) COLLATE Latin1_General_100_CI_AS NOT NULL,
        RetrainThreshold int           NOT NULL,
        HasChampion      bit           NOT NULL DEFAULT (0),
        PendingCount     int           NOT NULL DEFAULT (0),
        IsLive           bit           NOT NULL DEFAULT (0));

    INSERT INTO @Projects (ProjectId, Name, RetrainThreshold)
    SELECT p.ProjectId, p.Name, p.RetrainThreshold
    FROM dbo.Projects AS p
    WHERE p.IsArchived = 0;

    UPDATE x SET HasChampion = 1
    FROM @Projects AS x
    WHERE EXISTS (SELECT 1 FROM dbo.Models AS m WHERE m.ProjectId = x.ProjectId AND m.State = 'champion');

    UPDATE x SET PendingCount = (SELECT COUNT(*)
                                 FROM dbo.FeedbackItems AS f
                                 WHERE f.ProjectId = x.ProjectId AND f.Outcome = 1 AND f.ImageId IS NOT NULL AND f.RetrainingId IS NULL)
    FROM @Projects AS x
    WHERE x.HasChampion = 1;

    UPDATE x SET IsLive = 1
    FROM @Projects AS x
    WHERE x.HasChampion = 1
      AND EXISTS (SELECT 1 FROM dbo.TrainingRuns AS r WHERE r.ProjectId = x.ProjectId AND r.State = 'running' AND r.HeartbeatAt > @LiveSince);

    SELECT CAST(0 AS tinyint) AS Status;

    SELECT x.ProjectId, x.Name, x.RetrainThreshold, x.PendingCount,
           CAST(CASE WHEN x.RetrainThreshold > 0 AND x.PendingCount >= x.RetrainThreshold AND x.IsLive = 0 THEN 1 ELSE 0 END AS bit) AS IsDue
    FROM @Projects AS x
    WHERE x.HasChampion = 1
    ORDER BY x.Name, x.ProjectId;
END;
GO

/* ------------------------------------------------------------------------------------------
   app: re-training (Admin only)
------------------------------------------------------------------------------------------ */

-- Sets the threshold of a project: 0 done (also when it is already the value: nothing is
-- written), 1, 2 NULL or outside 0-10000, 4 no such project, 6 archived. UpdatedAt is left alone.
CREATE PROCEDURE app.usp_Retraining_SetThreshold
    @SessionToken binary(32),
    @ProjectId    int,
    @Threshold    int
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    SET TRANSACTION ISOLATION LEVEL READ COMMITTED;

    -- Never inside a caller's transaction (see the header of 002).
    SET IMPLICIT_TRANSACTIONS OFF;
    IF @@TRANCOUNT > 0
        THROW 50002, N'This procedure cannot be called inside a transaction.', 1;

    -- Parameters -> locals. No statement below uses a parameter.
    DECLARE @TokenHash binary(32) = CAST(HASHBYTES('SHA2_256', @SessionToken) AS binary(32));
    DECLARE @TargetId int = @ProjectId;
    DECLARE @Value int = @Threshold;

    DECLARE @Now datetime2(3) = SYSUTCDATETIME();

    DECLARE @ActorId int, @ActorKey varchar(50);
    EXEC internal.usp_Session_RequireAdmin @TokenHash, @Now, @ActorId OUTPUT, @ActorKey OUTPUT;

    IF @ActorId IS NULL
    BEGIN
        SELECT CAST(1 AS tinyint) AS Status;
        RETURN;
    END;

    IF @TargetId IS NULL OR @Value IS NULL OR @Value NOT BETWEEN 0 AND 10000
    BEGIN
        SELECT CAST(2 AS tinyint) AS Status;
        RETURN;
    END;

    DECLARE @Status tinyint, @StillAdmin bit = 0, @Found bit = 0, @Archived bit, @Current int;

    BEGIN TRY
        BEGIN TRANSACTION;

        -- Lock order (header): the project row first.
        SELECT @Found = 1, @Archived = IsArchived, @Current = RetrainThreshold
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
        ELSE IF @Current = @Value
            SET @Status = 0;   -- already so: nothing is written
        ELSE
        BEGIN
            UPDATE dbo.Projects SET RetrainThreshold = @Value WHERE ProjectId = @TargetId;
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

-- Starts a re-training. One row: Status, RetrainingId, FeedbackCount, ChampionModelId,
-- ChampionVersion, Seed, MaxMissRatePermille (all but Status NULL unless Status is 0; the last
-- two are those of the run that produced the Champion).
CREATE PROCEDURE app.usp_Retraining_Begin
    @SessionToken binary(32),
    @ProjectId    int,
    @Trigger      tinyint
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    SET TRANSACTION ISOLATION LEVEL READ COMMITTED;

    -- Never inside a caller's transaction (see the header of 002).
    SET IMPLICIT_TRANSACTIONS OFF;
    IF @@TRANCOUNT > 0
        THROW 50002, N'This procedure cannot be called inside a transaction.', 1;

    -- Parameters -> locals. No statement below uses a parameter.
    DECLARE @TokenHash binary(32) = CAST(HASHBYTES('SHA2_256', @SessionToken) AS binary(32));
    DECLARE @TargetId int = @ProjectId;
    DECLARE @Cause tinyint = @Trigger;

    DECLARE @Now datetime2(3) = SYSUTCDATETIME();

    -- The lease time of 006 (the same literal as in usp_TrainingRuns_Start).
    DECLARE @LiveSince datetime2(3) = DATEADD(second, -60, @Now);

    DECLARE @ActorId int, @ActorKey varchar(50);
    EXEC internal.usp_Session_RequireAdmin @TokenHash, @Now, @ActorId OUTPUT, @ActorKey OUTPUT;

    IF @ActorId IS NULL
    BEGIN
        SELECT CAST(1 AS tinyint) AS Status, CAST(NULL AS bigint) AS RetrainingId, CAST(NULL AS int) AS FeedbackCount,
               CAST(NULL AS bigint) AS ChampionModelId, CAST(NULL AS int) AS ChampionVersion,
               CAST(NULL AS int) AS Seed, CAST(NULL AS smallint) AS MaxMissRatePermille;
        RETURN;
    END;

    IF @TargetId IS NULL OR @Cause IS NULL OR @Cause NOT IN (1, 2)
    BEGIN
        SELECT CAST(2 AS tinyint) AS Status, CAST(NULL AS bigint) AS RetrainingId, CAST(NULL AS int) AS FeedbackCount,
               CAST(NULL AS bigint) AS ChampionModelId, CAST(NULL AS int) AS ChampionVersion,
               CAST(NULL AS int) AS Seed, CAST(NULL AS smallint) AS MaxMissRatePermille;
        RETURN;
    END;

    DECLARE @Status tinyint, @StillAdmin bit = 0, @Found bit = 0, @Archived bit, @Threshold int,
            @ChampionId bigint = NULL, @ChampionVersion int = NULL, @ChampionRunId bigint = NULL,
            @Seed int = NULL, @MaxMiss smallint = NULL, @Pending int = 0, @RunningBeat datetime2(3) = NULL,
            @Stamp binary(32), @NewId bigint = NULL;

    BEGIN TRY
        BEGIN TRANSACTION;

        -- Lock order (header): the project row first, held to the end. Feedback, images, runs and
        -- models of the project change only under this lock, so the pending count, the Champion
        -- and the test set stamp below describe one committed state.
        SELECT @Found = 1, @Archived = IsArchived, @Threshold = RetrainThreshold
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
            SELECT @ChampionId = m.ModelId, @ChampionVersion = m.Version, @ChampionRunId = m.TrainingRunId
            FROM dbo.Models AS m WITH (FORCESEEK (UQ_Models_Champion (ProjectId)))
            WHERE m.ProjectId = @TargetId AND m.State = 'champion';

            -- The run that produced the Champion exists as long as the model does (FK of 005).
            IF @ChampionRunId IS NOT NULL
                SELECT @Seed = r.Seed, @MaxMiss = r.MaxMissRatePermille
                FROM dbo.TrainingRuns AS r WITH (FORCESEEK (PK_TrainingRuns (TrainingRunId)))
                WHERE r.TrainingRunId = @ChampionRunId;

            SELECT @Pending = COUNT(*)
            FROM dbo.FeedbackItems AS f WITH (FORCESEEK (IX_FeedbackItems_Project (ProjectId)))
            WHERE f.ProjectId = @TargetId AND f.Outcome = 1 AND f.ImageId IS NOT NULL AND f.RetrainingId IS NULL;

            -- The running run of the project, if any (at most one: UQ_TrainingRuns_Running).
            SELECT @RunningBeat = r.HeartbeatAt
            FROM dbo.TrainingRuns AS r WITH (FORCESEEK (IX_TrainingRuns_Project (ProjectId)))
            WHERE r.ProjectId = @TargetId AND r.State = 'running';

            IF @ChampionId IS NULL
               OR (@Cause = 1 AND (@Threshold = 0 OR @Pending < @Threshold))
                SET @Status = 5;
            ELSE IF @RunningBeat > @LiveSince
                SET @Status = 7;   -- a live training: nothing is written
            ELSE
            BEGIN
                SET @Stamp = internal.ufn_TestSetStamp(@TargetId);

                -- A re-training left running belongs to an application that went away (or will be
                -- told not_running when it tries to complete).
                UPDATE r
                SET State = 'abandoned', FinishedAt = @Now
                FROM dbo.Retrainings AS r WITH (FORCESEEK (IX_Retrainings_Project (ProjectId)))
                WHERE r.ProjectId = @TargetId AND r.State = 'running';

                INSERT INTO dbo.Retrainings (ProjectId, State, [Trigger], FeedbackCount, TestStamp,
                                             ChampionModelId, ChampionVersion, StartedByUserId, StartedAt)
                VALUES (@TargetId, 'running', @Cause, @Pending, @Stamp,
                        @ChampionId, @ChampionVersion, @ActorId, @Now);
                SET @NewId = CAST(SCOPE_IDENTITY() AS bigint);

                -- The pending pictures are used by this re-training, whatever its outcome.
                UPDATE f
                SET RetrainingId = @NewId
                FROM dbo.FeedbackItems AS f WITH (FORCESEEK (IX_FeedbackItems_Project (ProjectId)))
                WHERE f.ProjectId = @TargetId AND f.Outcome = 1 AND f.ImageId IS NOT NULL AND f.RetrainingId IS NULL;

                -- Retention: the newest 50 re-trainings of the project are kept.
                DELETE r
                FROM dbo.Retrainings AS r WITH (FORCESEEK (IX_Retrainings_Project (ProjectId, RetrainingId)))
                WHERE r.ProjectId = @TargetId
                  AND r.RetrainingId < (SELECT MIN(k.RetrainingId)
                                        FROM (SELECT TOP (50) t.RetrainingId
                                              FROM dbo.Retrainings AS t WITH (FORCESEEK (IX_Retrainings_Project (ProjectId)))
                                              WHERE t.ProjectId = @TargetId
                                              ORDER BY t.RetrainingId DESC) AS k);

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
        SELECT @Status AS Status, CAST(NULL AS bigint) AS RetrainingId, CAST(NULL AS int) AS FeedbackCount,
               CAST(NULL AS bigint) AS ChampionModelId, CAST(NULL AS int) AS ChampionVersion,
               CAST(NULL AS int) AS Seed, CAST(NULL AS smallint) AS MaxMissRatePermille;
        RETURN;
    END;

    SELECT @Status AS Status, @NewId AS RetrainingId, @Pending AS FeedbackCount,
           @ChampionId AS ChampionModelId, @ChampionVersion AS ChampionVersion,
           @Seed AS Seed, @MaxMiss AS MaxMissRatePermille;
END;
GO

-- Closes a running re-training that did not reach a decision: 0 done, 1, 2 (@State is 'failed'
-- with a reason code of the stable form, or 'cancelled' without one), 4 no such re-training,
-- 5 it is not running any more. Works on an archived project too (it only closes the row).
CREATE PROCEDURE app.usp_Retraining_Finish
    @SessionToken binary(32),
    @RetrainingId bigint,
    @State        varchar(10),     -- each text parameter is one longer than its column (header of 003)
    @ReasonCode   nvarchar(41)     -- nvarchar: a non-ASCII character reaches the check instead of a best-fit ASCII lookalike
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    SET TRANSACTION ISOLATION LEVEL READ COMMITTED;

    -- Never inside a caller's transaction (see the header of 002).
    SET IMPLICIT_TRANSACTIONS OFF;
    IF @@TRANCOUNT > 0
        THROW 50002, N'This procedure cannot be called inside a transaction.', 1;

    -- Parameters -> locals. No statement below uses a parameter.
    DECLARE @TokenHash binary(32) = CAST(HASHBYTES('SHA2_256', @SessionToken) AS binary(32));
    DECLARE @TargetRetrainingId bigint = @RetrainingId;
    DECLARE @NewState varchar(10) = @State;
    DECLARE @NewReason nvarchar(41) = @ReasonCode;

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

    IF @TargetRetrainingId IS NULL
       OR @State9 IS NULL
       -- A reason code exactly for a failed re-training, of the stable form.
       OR (@State9 = 'failed' AND (@NewReason IS NULL
                                   -- nvarchar: count characters; a space is refused by the pattern below
                                   OR LEN(@NewReason) NOT BETWEEN 1 AND 40
                                   OR @NewReason COLLATE Latin1_General_100_BIN2 LIKE '%[^a-z0-9_]%'))
       OR (@State9 = 'cancelled' AND @NewReason IS NOT NULL)
    BEGIN
        SELECT CAST(2 AS tinyint) AS Status;
        RETURN;
    END;

    -- Checked above to be lower-case ASCII letters, digits and '_': the conversion changes nothing.
    DECLARE @Reason40 varchar(40) = CAST(@NewReason AS varchar(40));

    -- The project of the re-training, without a lock (it never changes): the project row is locked first.
    DECLARE @TargetId int;
    SELECT @TargetId = ProjectId FROM dbo.Retrainings WHERE RetrainingId = @TargetRetrainingId;

    IF @TargetId IS NULL
    BEGIN
        SELECT CAST(4 AS tinyint) AS Status;
        RETURN;
    END;

    DECLARE @Status tinyint, @StillAdmin bit = 0, @CurrentState varchar(9) = NULL;

    BEGIN TRY
        BEGIN TRANSACTION;

        SELECT @TargetId = ProjectId
        FROM dbo.Projects WITH (UPDLOCK, HOLDLOCK)
        WHERE ProjectId = @TargetId;

        -- The re-training again, under the project lock (it may have been pruned meanwhile).
        SELECT @CurrentState = r.State
        FROM dbo.Retrainings AS r WITH (UPDLOCK, HOLDLOCK, FORCESEEK (PK_Retrainings (RetrainingId)))
        WHERE r.RetrainingId = @TargetRetrainingId AND r.ProjectId = @TargetId;

        SELECT @StillAdmin = 1
        FROM internal.tvf_ValidSession(@TokenHash, @Now)
        WHERE UserId = @ActorId AND Role = 'Admin';

        IF @StillAdmin = 0
            SET @Status = 1;
        ELSE IF @CurrentState IS NULL
            SET @Status = 4;
        ELSE IF @CurrentState <> 'running'
            SET @Status = 5;
        ELSE
        BEGIN
            UPDATE dbo.Retrainings
            SET State = @State9, FinishedAt = @Now, ReasonCode = @Reason40
            WHERE RetrainingId = @TargetRetrainingId;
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

-- Records the comparison and applies the promotion rule, in one transaction. First result set,
-- one row: Status, Decision, ReasonCode (Decision only at 0; ReasonCode at 0 for 'kept' and at
-- 5, the reason of the conflict). Only at 0, a second result set: ModelKey of the models deleted
-- by the rule of the newest 3 archived (empty unless promoted).
CREATE PROCEDURE app.usp_Retraining_Complete
    @SessionToken           binary(32),
    @RetrainingId           bigint,
    @ChallengerModelId      bigint,
    @ChampionTruePositives  int,
    @ChampionFalseNegatives int,
    @ChampionFalsePositives int,
    @ChampionTrueNegatives  int,
    @ChampionAurocPermyriad smallint,
    @ChampionReport         nvarchar(max)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    SET TRANSACTION ISOLATION LEVEL READ COMMITTED;

    -- Never inside a caller's transaction (see the header of 002).
    SET IMPLICIT_TRANSACTIONS OFF;
    IF @@TRANCOUNT > 0
        THROW 50002, N'This procedure cannot be called inside a transaction.', 1;

    -- Parameters -> locals. No statement below uses a parameter.
    DECLARE @TokenHash binary(32) = CAST(HASHBYTES('SHA2_256', @SessionToken) AS binary(32));
    DECLARE @TargetRetrainingId bigint = @RetrainingId;
    DECLARE @ChallengerId bigint = @ChallengerModelId;
    DECLARE @ChampTp int = @ChampionTruePositives;
    DECLARE @ChampFn int = @ChampionFalseNegatives;
    DECLARE @ChampFp int = @ChampionFalsePositives;
    DECLARE @ChampTn int = @ChampionTrueNegatives;
    DECLARE @ChampAuroc smallint = @ChampionAurocPermyriad;
    DECLARE @Report nvarchar(max) = @ChampionReport;

    DECLARE @Now datetime2(3) = SYSUTCDATETIME();

    DECLARE @ActorId int, @ActorKey varchar(50);
    EXEC internal.usp_Session_RequireAdmin @TokenHash, @Now, @ActorId OUTPUT, @ActorKey OUTPUT;

    IF @ActorId IS NULL
    BEGIN
        SELECT CAST(1 AS tinyint) AS Status, CAST(NULL AS varchar(8)) AS Decision, CAST(NULL AS varchar(40)) AS ReasonCode;
        RETURN;
    END;

    IF @TargetRetrainingId IS NULL
       OR @ChallengerId IS NULL
       OR @ChampTp IS NULL OR @ChampTp < 0
       OR @ChampFn IS NULL OR @ChampFn < 0
       OR @ChampFp IS NULL OR @ChampFp < 0
       OR @ChampTn IS NULL OR @ChampTn < 0
       OR @ChampAuroc NOT BETWEEN 0 AND 10000   -- NULL is allowed: the AUROC could not be measured
       -- DATALENGTH first: ISJSON is not run on an oversized text.
       OR @Report IS NULL OR DATALENGTH(@Report) > 524288 OR ISJSON(@Report) <> 1
    BEGIN
        SELECT CAST(2 AS tinyint) AS Status, CAST(NULL AS varchar(8)) AS Decision, CAST(NULL AS varchar(40)) AS ReasonCode;
        RETURN;
    END;

    -- The project of the re-training, without a lock (it never changes): the project row is locked first.
    DECLARE @TargetId int;
    SELECT @TargetId = ProjectId FROM dbo.Retrainings WHERE RetrainingId = @TargetRetrainingId;

    IF @TargetId IS NULL
    BEGIN
        SELECT CAST(4 AS tinyint) AS Status, CAST(NULL AS varchar(8)) AS Decision, CAST(NULL AS varchar(40)) AS ReasonCode;
        RETURN;
    END;

    DECLARE @Status tinyint, @StillAdmin bit = 0, @Archived bit,
            @RetrainingState varchar(9) = NULL, @StartStamp binary(32), @StartChampionId bigint, @StartedAt datetime2(3),
            @ModelProjectId int = NULL, @ModelState varchar(10), @ModelVersion int, @ModelRunId bigint,
            @TestOk int, @TestDefect int, @ChallTp int, @ChallFn int, @ChallFp int, @ChallTn int,
            @RunStartedAt datetime2(3) = NULL, @CurrentChampionId bigint = NULL,
            @Decision varchar(8) = NULL, @Reason varchar(40) = NULL;
    DECLARE @Removed TABLE (ModelKey uniqueidentifier NOT NULL);

    BEGIN TRY
        BEGIN TRANSACTION;

        -- Lock order (header): the project row first. Every write of this project's runs, models,
        -- images and re-trainings waits here, so the Champion, the Challenger and the test set
        -- checked below are those of the moment of COMMIT.
        SELECT @Archived = IsArchived
        FROM dbo.Projects WITH (UPDLOCK, HOLDLOCK)
        WHERE ProjectId = @TargetId;

        -- The re-training again, under the project lock (it may have been pruned meanwhile).
        SELECT @RetrainingState = r.State, @StartStamp = r.TestStamp, @StartChampionId = r.ChampionModelId, @StartedAt = r.StartedAt
        FROM dbo.Retrainings AS r WITH (UPDLOCK, HOLDLOCK, FORCESEEK (PK_Retrainings (RetrainingId)))
        WHERE r.RetrainingId = @TargetRetrainingId AND r.ProjectId = @TargetId;

        -- The model the client names, through its primary key: it may belong to another project
        -- (header); then it is only compared, never changed.
        SELECT @ModelProjectId = m.ProjectId, @ModelState = m.State, @ModelVersion = m.Version, @ModelRunId = m.TrainingRunId,
               @TestOk = m.TestOkCount, @TestDefect = m.TestDefectCount,
               @ChallTp = m.TruePositives, @ChallFn = m.FalseNegatives, @ChallFp = m.FalsePositives, @ChallTn = m.TrueNegatives
        FROM dbo.Models AS m WITH (FORCESEEK (PK_Models (ModelId)))
        WHERE m.ModelId = @ChallengerId;

        SELECT @StillAdmin = 1
        FROM internal.tvf_ValidSession(@TokenHash, @Now)
        WHERE UserId = @ActorId AND Role = 'Admin';

        IF @StillAdmin = 0
            SET @Status = 1;
        ELSE IF @RetrainingState IS NULL OR @ModelProjectId IS NULL
            SET @Status = 4;
        ELSE IF @Archived = 1
            SET @Status = 6;
        ELSE IF @RetrainingState <> 'running'
        BEGIN
            SET @Status = 5;
            SET @Reason = 'not_running';
        END
        ELSE
        BEGIN
            -- The run of a model of this project: it exists as long as the model does (FK of 005).
            IF @ModelProjectId = @TargetId
                SELECT @RunStartedAt = t.StartedAt
                FROM dbo.TrainingRuns AS t WITH (FORCESEEK (PK_TrainingRuns (TrainingRunId)))
                WHERE t.TrainingRunId = @ModelRunId;

            SELECT @CurrentChampionId = m.ModelId
            FROM dbo.Models AS m WITH (FORCESEEK (UQ_Models_Champion (ProjectId)))
            WHERE m.ProjectId = @TargetId AND m.State = 'champion';

            IF @ModelProjectId <> @TargetId OR @ModelState <> 'challenger' OR @RunStartedAt IS NULL OR @RunStartedAt < @StartedAt
            BEGIN
                SET @Status = 5;
                SET @Reason = 'challenger_invalid';
            END
            ELSE IF @CurrentChampionId IS NULL OR @CurrentChampionId <> @StartChampionId
            BEGIN
                SET @Status = 5;
                SET @Reason = 'champion_changed';
            END
            ELSE IF internal.ufn_TestSetStamp(@TargetId) <> @StartStamp
            BEGIN
                SET @Status = 5;
                SET @Reason = 'test_set_changed';
            END
            -- The Champion's matrix must cover exactly the test set the Challenger was measured
            -- on. Checked after the conflicts: a test set that changed while the Challenger was
            -- trained usually changes these sums too, and the answer for it is test_set_changed.
            ELSE IF CAST(@ChampTp AS bigint) + @ChampFn <> @TestDefect OR CAST(@ChampFp AS bigint) + @ChampTn <> @TestOk
                SET @Status = 2;
            ELSE
            BEGIN
                -- The rule (docs/feedback.md), also CK_Retrainings_Decision. bigint: no overflow.
                IF @ChallFn > @ChampFn
                    SELECT @Decision = 'kept', @Reason = 'more_missed_defects';
                ELSE IF CAST(@ChallTp AS bigint) + @ChallTn > CAST(@ChampTp AS bigint) + @ChampTn
                    SELECT @Decision = 'promoted', @Reason = NULL;
                ELSE
                    SELECT @Decision = 'kept', @Reason = 'not_better';

                UPDATE dbo.Retrainings
                SET State = 'done', FinishedAt = @Now,
                    ChallengerModelId = @ChallengerId, ChallengerVersion = @ModelVersion,
                    TestOkCount = @TestOk, TestDefectCount = @TestDefect,
                    ChampionTruePositives = @ChampTp, ChampionFalseNegatives = @ChampFn,
                    ChampionFalsePositives = @ChampFp, ChampionTrueNegatives = @ChampTn,
                    ChallengerTruePositives = @ChallTp, ChallengerFalseNegatives = @ChallFn,
                    ChallengerFalsePositives = @ChallFp, ChallengerTrueNegatives = @ChallTn,
                    ChampionAurocPermyriad = @ChampAuroc, ChampionReport = @Report,
                    Decision = @Decision, ReasonCode = @Reason
                WHERE RetrainingId = @TargetRetrainingId;

                IF @Decision = 'promoted'
                BEGIN
                    -- The former Champion first, for the filtered unique index (as usp_Models_SetChampion).
                    UPDATE m
                    SET State = 'archived', UpdatedAt = @Now
                    FROM dbo.Models AS m WITH (FORCESEEK (UQ_Models_Champion (ProjectId)))
                    WHERE m.ProjectId = @TargetId AND m.State = 'champion';

                    UPDATE dbo.Models
                    SET State = 'champion', UpdatedAt = @Now
                    WHERE ModelId = @ChallengerId;

                    -- Pruning: the champion, the challenger and the newest 3 archived models are kept.
                    DELETE m
                    OUTPUT deleted.ModelKey INTO @Removed (ModelKey)
                    FROM dbo.Models AS m WITH (FORCESEEK (UQ_Models_Project_Version (ProjectId)))
                    WHERE m.ProjectId = @TargetId
                      AND m.State = 'archived'
                      AND m.ModelId NOT IN (SELECT TOP (3) k.ModelId
                                            FROM dbo.Models AS k WITH (FORCESEEK (UQ_Models_Project_Version (ProjectId)))
                                            WHERE k.ProjectId = @TargetId AND k.State = 'archived'
                                            ORDER BY k.Version DESC);
                END;

                SET @Status = 0;
            END;
        END;

        COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH;

    IF @Status = 5
    BEGIN
        SELECT @Status AS Status, CAST(NULL AS varchar(8)) AS Decision, @Reason AS ReasonCode;
        RETURN;
    END;

    IF @Status <> 0
    BEGIN
        SELECT @Status AS Status, CAST(NULL AS varchar(8)) AS Decision, CAST(NULL AS varchar(40)) AS ReasonCode;
        RETURN;
    END;

    SELECT @Status AS Status, @Decision AS Decision, @Reason AS ReasonCode;

    SELECT ModelKey FROM @Removed;
END;
GO

-- The re-trainings of a project, newest first, at most 20: 0 and the rows, 1, 2 NULL, 4 no such
-- project. Works on an archived project too.
CREATE PROCEDURE app.usp_Retraining_List
    @SessionToken binary(32),
    @ProjectId    int
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    SET TRANSACTION ISOLATION LEVEL READ COMMITTED;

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

    IF NOT EXISTS (SELECT 1 FROM dbo.Projects WHERE ProjectId = @TargetId)
    BEGIN
        SELECT CAST(4 AS tinyint) AS Status;
        RETURN;
    END;

    -- Two statements (header): the re-trainings first, then the names of who started them. The
    -- columns keep the types and collations of dbo.Retrainings.
    DECLARE @Rows TABLE (
        RetrainingId             bigint       NOT NULL PRIMARY KEY,
        State                    varchar(9)   COLLATE Latin1_General_100_BIN2 NOT NULL,
        [Trigger]                tinyint      NOT NULL,
        FeedbackCount            int          NOT NULL,
        StartedAt                datetime2(3) NOT NULL,
        FinishedAt               datetime2(3) NULL,
        StartedByUserId          int          NOT NULL,
        Decision                 varchar(8)   COLLATE Latin1_General_100_BIN2 NULL,
        ReasonCode               varchar(40)  COLLATE Latin1_General_100_BIN2 NULL,
        ChampionVersion          int          NOT NULL,
        ChallengerVersion        int          NULL,
        TestOkCount              int          NULL,
        TestDefectCount          int          NULL,
        ChampionTruePositives    int          NULL,
        ChampionFalseNegatives   int          NULL,
        ChampionFalsePositives   int          NULL,
        ChampionTrueNegatives    int          NULL,
        ChallengerTruePositives  int          NULL,
        ChallengerFalseNegatives int          NULL,
        ChallengerFalsePositives int          NULL,
        ChallengerTrueNegatives  int          NULL);

    INSERT INTO @Rows
    SELECT TOP (20)
           r.RetrainingId, r.State, r.[Trigger], r.FeedbackCount, r.StartedAt, r.FinishedAt, r.StartedByUserId,
           r.Decision, r.ReasonCode, r.ChampionVersion, r.ChallengerVersion, r.TestOkCount, r.TestDefectCount,
           r.ChampionTruePositives, r.ChampionFalseNegatives, r.ChampionFalsePositives, r.ChampionTrueNegatives,
           r.ChallengerTruePositives, r.ChallengerFalseNegatives, r.ChallengerFalsePositives, r.ChallengerTrueNegatives
    FROM dbo.Retrainings AS r
    WHERE r.ProjectId = @TargetId
    ORDER BY r.RetrainingId DESC;

    SELECT CAST(0 AS tinyint) AS Status;

    SELECT x.RetrainingId, x.State, x.[Trigger], x.FeedbackCount, x.StartedAt, x.FinishedAt, u.Username AS StartedBy,
           x.Decision, x.ReasonCode, x.ChampionVersion, x.ChallengerVersion, x.TestOkCount, x.TestDefectCount,
           x.ChampionTruePositives, x.ChampionFalseNegatives, x.ChampionFalsePositives, x.ChampionTrueNegatives,
           x.ChallengerTruePositives, x.ChallengerFalseNegatives, x.ChallengerFalsePositives, x.ChallengerTrueNegatives
    FROM @Rows AS x
    JOIN dbo.Users AS u ON u.UserId = x.StartedByUserId
    ORDER BY x.RetrainingId DESC;
END;
GO

-- No new grants: GRANT EXECUTE ON SCHEMA::app TO licenta_app (001) covers the procedures above;
-- dbo.FeedbackItems, dbo.Retrainings and the new functions in schema internal are reached only
-- through ownership chaining.

INSERT INTO dbo.SchemaVersion (Version, Description) VALUES (9, N'Feedback on inspections and re-training from feedback');
GO
