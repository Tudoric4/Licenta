/*
    Migration 011 - taking back a feedback given by mistake.
    Contract: docs/feedback.md, sections "Decizii" and "Baza de date (migrarea 011)". Target:
    SQL Server 2019+ (Express). Requires migration 010.

    Runs in the current database. Batches are separated by GO on its own line; the runner
    (db/setup.ps1, test fixtures) executes all batches on one connection inside one
    transaction, so this file contains no BEGIN TRAN / COMMIT of its own. It applies on top of a
    database at version 10 that already holds data: no table and no row is changed.

    What it adds.

    1. dbo.FeedbackUndos: who took back which feedback, and when, with the keys of the files of
       the picture that undo removed.
    2. app.usp_Feedback_Undo: removes one feedback, named by its FeedbackId together with its
       InspectionId, and, when that feedback added a picture to the dataset and the picture is
       still there, exactly that picture and its annotation. The inspection can then receive a
       feedback again.
    3. app.usp_Feedback_Add (009) is re-stated in full with one change: the answer 3 ("the
       inspection already has a feedback") now carries the FeedbackId of that feedback, so a
       caller that is shown an existing feedback can name it when it asks to take it back.
       Nothing else about the procedure changes: what it checks, writes and returns for every
       other status is the text of 009. The id tells nothing new: any active user is told 3
       for an inspection that has a feedback (that is how "one feedback per inspection" is
       enforced), and naming a feedback gives no right over it (the undo answers 8).
    4. app.usp_Retraining_Queue_List (009) is re-stated in full with one change: its count of
       the pending pictures reads dbo.FeedbackItems through the covering index
       IX_FeedbackItems_Project, by a hint, so that it cannot be the victim of a deadlock with a
       procedure that deletes a feedback row (the note above the procedure).

    The undo names the feedback, not the inspection. An inspection can have had several
    feedbacks, one after another (given, taken back, given again). A call that carried only the
    InspectionId would remove whatever feedback the inspection has now: an undo whose answer was
    lost and that is sent again would take back, with its picture, a feedback somebody else gave
    in between. FeedbackId is an identity and is never reused, so the pair (FeedbackId,
    InspectionId) is matched under the project lock and a call can only ever remove the feedback
    its caller was shown.

    A repeated undo is the same success. A call that names a feedback which is gone, and for
    which dbo.FeedbackUndos still holds the row of its undo, is answered 0 with the keys that
    undo returned, when the caller is the user who took it back or an Admin. It writes nothing:
    no second audit row, no change of any row. This is what lets an application whose first
    answer was lost delete the files of the removed picture. The keys are returned only while
    no image and no annotation uses them (nothing can, unless a client reuses a key on
    purpose): a file a row refers to is never named for deletion. Anyone else, and a feedback
    whose undo row has left the newest 1 000, is answered 4.

    The rules, all decided here from the session token (docs/feedback.md):
    - Who: the user who gave the feedback, or any active Admin. The role is read from the
      session (internal.tvf_ValidSession) under the locks, never received. Anyone else is
      answered 8: he learns that the feedback he named exists and is not his (which the answer
      3 of usp_Feedback_Add tells any active user anyway), and nothing about who gave it, what
      was confirmed or what became of the picture.
    - Until when, for a feedback whose picture is in the dataset: only while no model can have
      learned from the picture and nothing may be reading it.
      5, for good (the correction belongs to an Admin, on the Dataset page):
        - a re-training has taken the picture (FeedbackItems.RetrainingId IS NOT NULL), or
        - the project has a training run in state 'succeeded' that started at or after the
          moment the feedback was given (TrainingRuns.StartedAt >= FeedbackItems.CreatedAt).
          Why this direction. A run trains on the dataset as it is when usp_TrainingRuns_Start
          holds the project's row: the application reads the dataset first and the start is
          refused unless the dataset stamp is still the one it read (010, status 5). A picture
          is in that dataset only if the transaction of its usp_Feedback_Add committed before
          that read, so its CreatedAt (taken when that call began) is earlier than the run's
          StartedAt (taken when the start began, after the read). Both are datetime2(3) values
          of this server's clock, hence ">=". The other way round the rule errs on the safe
          side: a feedback that began just before a start and committed just after it, or
          one given at the same reading of the clock as a start (the clock can stand still
          for several milliseconds), is refused although that run did not read its picture. A plain training run and a
          re-training begun before the feedback was given set no RetrainingId; this is the
          rule that covers them.
      7, for now (the picture may be in use; nothing is written):
        - the project has a running re-training, or
        - a live training run (its lease was renewed in the last 60 seconds), or
        - a training run still in state 'running' that started at or after the feedback was
          given, live or not: usp_TrainingRuns_Complete (010) records the model of a running
          run whatever the age of its lease, so an application that lost the database for a
          while can still turn that run into a model that learned from the picture.
      A feedback that has no picture in the dataset (Outcome 2 or 3, or a picture an Admin
      deleted since) is only a row: it is taken back whatever was trained or is running.
    - What is removed, in one transaction: the annotation and the image row of that picture,
      the feedback row; one row is written to dbo.FeedbackUndos. The files are deleted by the
      caller afterwards, with the keys returned here (the row first, then the files).

    What the database guarantees.
    - The fixed test set cannot be touched. The only image this procedure can delete is the one
      named by FeedbackItems.ImageId of the feedback being taken back. That column is written by
      usp_Feedback_Add alone, with the identity of the image the same call inserted, and changes
      afterwards only to NULL (the cascade of FK_FeedbackItems_Images); the application login
      has no right on the table. On top of that the image is read, and deleted, only through a
      predicate that names the feedback's project, Source = 'feedback' and Split = 'train', and
      it must have been created by the same user at the same instant as the feedback (both
      values are written by usp_Feedback_Add from one variable each). A row that fails any of
      these - a test picture, an imported picture, the picture of another feedback, a picture of
      another project - is answered 5 and nothing is written. CK_Images_FeedbackIsTrain (003)
      says the same from the other side: a 'feedback' image is never a test image.
    - No picture is removed that a model on record learned from: not one a re-training took,
      and not one that was in the dataset when a run that succeeded, or may still succeed,
      started. "On record" is every run dbo.TrainingRuns still holds: the newest 50 of the
      project and every run whose model exists (005), so every Champion, Challenger and
      archived model is covered. Not covered: a run that was deleted by that retention (its
      model is gone too), and a server clock that was set back between the two calls.
    - The undo is recorded: the feedback row is deleted and its audit row inserted in the same
      transaction, or neither. A repeated undo adds nothing to the record.

    Security model: unchanged from 001-010 (see their headers).
    - Any active user may call the two procedures (internal.usp_Session_RequireUser); the
      session is checked again inside the transaction and under the locks, together with the
      role where the role matters.
    - The session token becomes its SHA2_256 hash in a local variable in the first DECLARE and
      appears in no other statement and in no function call after that (SQL Server keeps
      parameter values in execution plans).
    - No dynamic SQL. No OPTION (RECOMPILE). Parameters are copied into locals in the first
      DECLAREs; no statement uses a parameter.
    - No procedure runs inside a caller's transaction (THROW 50002), as in 002.
    - No new grant: the procedures are in schema app (GRANT EXECUTE ON SCHEMA::app TO
      licenta_app, 001); the new table gets no grant and is reached only through ownership
      chaining.
    - Bounded growth. dbo.FeedbackUndos gets rows only from usp_Feedback_Undo, with a valid
      session, one for each feedback row really deleted (FeedbackId is unique in it), and keeps
      the newest 1 000 rows per project (the same call deletes older ones). A user who gives
      and takes back a feedback again and again leaves at most one feedback row and at most
      1 000 audit rows; repeating an undo writes nothing.

    Check order of usp_Feedback_Undo (docs/feedback.md): authorization (1), input (2), no such
    feedback (4; or 0 for the repetition of an undo already applied), not the owner (8),
    archived (6), used or not the feedback's own picture (5), a running re-training or training
    run (7).

    Lock order and why the procedures cannot deadlock: the rule of 003-009. The ProjectId of the
    feedback (or, when the feedback is gone, of its undo row) is read first without a lock (it
    never changes: a feedback belongs to the project of its inspection); then the project's row
    is locked (UPDLOCK, HOLDLOCK) and held to the end, and only then the feedback row, the undo
    row, the image, the annotation, the re-trainings and the runs of that project are read or
    written. So an undo is serialized with every other writer of the project: a second undo of
    the same feedback (it finds the undo row of the first), usp_Feedback_Add for the same
    inspection (it sees the inspection free only after the undo committed, and the feedback it
    writes has another id), usp_Retraining_Begin (it either took the picture first, and the undo
    answers 7 or 5, or counts the pending pictures without it), usp_Images_Delete (the undo then
    finds no image and removes the row only), the start of a training run and its completion.
    Statements that find rows by ProjectId carry FORCESEEK on an index that starts with
    ProjectId. The others read single keys: the feedback row through its primary key and the
    undo row through UQ_FeedbackUndos_Feedback, both rows of this project (the two reads made
    before the project is locked touch one index each, so they hold no key while they wait);
    the annotation through its primary key, the ImageId of an image of this project whose row
    is locked here.
    That read takes no key-range lock (no HOLDLOCK): an annotation of an image is inserted,
    changed or deleted only by a transaction that holds the row of the image's project
    (usp_Annotations_Save, usp_Annotations_Delete, usp_Images_SetLabel and usp_Images_Delete
    of 003, usp_Feedback_Add, this procedure), and this transaction holds it, so nothing can
    appear under that key before the image is deleted; a range lock would only reach the
    annotation keys of other projects' images and make their usp_Annotations_Save wait. The
    repetition of an undo also reads one key of UQ_Images_FileKey and one of
    UQ_Annotations_MaskKey, which may belong to another project: a transaction of another
    project holds a lock there only while it holds its own project's row, and it never waits
    for this project's row, so these waits cannot close a circle (header of 009). The cascade
    of FK_FeedbackItems_Images finds no row: the feedback row is deleted before the image.
*/

IF OBJECT_ID(N'dbo.SchemaVersion', N'U') IS NULL
    THROW 50000, N'Migration 011 requires migration 010, which has not been applied to this database.', 1;
IF NOT EXISTS (SELECT 1 FROM dbo.SchemaVersion WHERE Version = 10)
    THROW 50000, N'Migration 011 requires migration 010, which has not been applied to this database.', 1;
IF EXISTS (SELECT 1 FROM dbo.SchemaVersion WHERE Version >= 11)
    THROW 50000, N'Migration 011 has already been applied to this database.', 1;
GO

/* ------------------------------------------------------------------------------------------
   Table
------------------------------------------------------------------------------------------ */

-- One row for each feedback taken back: what it was, who had given it, who took it back, and
-- the files of the picture that left the dataset with it.
CREATE TABLE dbo.FeedbackUndos
(
    UndoId         bigint       NOT NULL IDENTITY(1, 1) CONSTRAINT PK_FeedbackUndos PRIMARY KEY,
    ProjectId      int          NOT NULL CONSTRAINT FK_FeedbackUndos_Projects REFERENCES dbo.Projects (ProjectId),
    -- The row that was deleted. No foreign keys: it does not exist any more, and its inspection
    -- may be deleted by the retention of 007.
    FeedbackId     bigint       NOT NULL CONSTRAINT CK_FeedbackUndos_FeedbackId CHECK (FeedbackId > 0),
    InspectionId   bigint       NOT NULL CONSTRAINT CK_FeedbackUndos_InspectionId CHECK (InspectionId > 0),
    -- What had been confirmed. DATALENGTH = LEN rejects trailing spaces.
    Label          varchar(6)   COLLATE Latin1_General_100_BIN2 NOT NULL
                                CONSTRAINT CK_FeedbackUndos_Label CHECK (Label IN ('ok', 'defect') AND DATALENGTH(Label) = LEN(Label)),
    Outcome        tinyint      NOT NULL CONSTRAINT CK_FeedbackUndos_Outcome CHECK (Outcome IN (1, 2, 3)),
    -- The picture this undo removed from the dataset; NULL when it removed none. No foreign
    -- key: the image row is gone.
    ImageId        bigint       NULL CONSTRAINT CK_FeedbackUndos_ImageId CHECK (ImageId > 0),
    -- Where the files of that picture are: what the undo answered, kept so that the same call
    -- sent again can be given the same answer. Format is the image's (CK_Images_Format); a
    -- feedback picture is a PNG.
    StorageKey     uniqueidentifier NULL,
    FileKey        uniqueidentifier NULL,
    Format         varchar(4)   COLLATE Latin1_General_100_BIN2 NULL
                                CONSTRAINT CK_FeedbackUndos_Format CHECK (Format IN ('jpg', 'png', 'bmp', 'webp') AND DATALENGTH(Format) = LEN(Format)),
    MaskKey        uniqueidentifier NULL,
    GivenByUserId  int          NOT NULL CONSTRAINT FK_FeedbackUndos_GivenBy REFERENCES dbo.Users (UserId),
    GivenAt        datetime2(3) NOT NULL,
    -- The session's user, written by usp_Feedback_Undo.
    UndoneByUserId int          NOT NULL CONSTRAINT FK_FeedbackUndos_UndoneBy REFERENCES dbo.Users (UserId),
    UndoneAt       datetime2(3) NOT NULL,
    -- Only a feedback that had added a picture can have one removed.
    CONSTRAINT CK_FeedbackUndos_Image CHECK (Outcome = 1 OR ImageId IS NULL),
    -- The file keys exactly when a picture was removed; a mask only with a picture.
    CONSTRAINT CK_FeedbackUndos_Files CHECK (
        (ImageId IS NULL AND StorageKey IS NULL AND FileKey IS NULL AND Format IS NULL AND MaskKey IS NULL)
        OR (ImageId IS NOT NULL AND StorageKey IS NOT NULL AND FileKey IS NOT NULL AND Format IS NOT NULL))
);
GO
-- A feedback row is deleted once (FeedbackId is an identity, never reused): one undo row for it.
-- Also how a repeated undo finds the row of the first; the included columns are what its first
-- read (before the project is locked) needs, so that read touches this index alone.
CREATE UNIQUE INDEX UQ_FeedbackUndos_Feedback ON dbo.FeedbackUndos (FeedbackId) INCLUDE (ProjectId, InspectionId);
GO
-- The undos of a project, newest first: the retention delete.
CREATE INDEX IX_FeedbackUndos_Project ON dbo.FeedbackUndos (ProjectId, UndoId DESC);
GO

/* ------------------------------------------------------------------------------------------
   app: feedback (any active user)
------------------------------------------------------------------------------------------ */

-- Body of 009 with one change: the answer 3 carries the FeedbackId of the feedback the
-- inspection already has (header, point 3).
-- Records what the user says about a recorded inspection and, when it may, copies the picture
-- into the training part of the dataset (docs/feedback.md). One row: Status, FeedbackId, Outcome,
-- ImageId, PendingCount, RetrainThreshold (all but Status NULL unless Status is 0, except
-- FeedbackId, which is also set when Status is 3; ImageId NULL unless Outcome is 1).
ALTER PROCEDURE app.usp_Feedback_Add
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
            @ModelVersion int, @InspectionName nvarchar(260), @Duplicate bit = 0, @ExistingId bigint = NULL, @ImageCount int = 0,
            @Outcome tinyint = NULL, @SameContent bit = 0, @NearTest bit = 0, @NearGroup uniqueidentifier = NULL,
            @GroupSize int = 0, @GroupKey uniqueidentifier, @ImageName nvarchar(150), @ImageId bigint = NULL,
            @FeedbackId bigint = NULL, @Boundary bigint = NULL, @Pending int = NULL;

    BEGIN TRY
        BEGIN TRANSACTION;

        -- Lock order (header of 009): the project row first, held to the end.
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
            -- project row, so this check cannot be overtaken. Its id is returned with 3: the
            -- caller is shown a feedback and must be able to name it (usp_Feedback_Undo).
            SELECT @Duplicate = 1, @ExistingId = f.FeedbackId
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
        -- 3: the feedback the inspection already has. Every other refusal names nothing.
        SELECT @Status AS Status, CASE WHEN @Status = 3 THEN @ExistingId END AS FeedbackId, CAST(NULL AS tinyint) AS Outcome,
               CAST(NULL AS bigint) AS ImageId, CAST(NULL AS int) AS PendingCount, CAST(NULL AS int) AS RetrainThreshold;
        RETURN;
    END;

    SELECT @Status AS Status, @FeedbackId AS FeedbackId, @Outcome AS Outcome, @ImageId AS ImageId,
           @Pending AS PendingCount, @Threshold AS RetrainThreshold;
END;
GO

-- Body of 009 with one change: the count of the pending pictures names its index. Without a
-- hint the optimizer may count through IX_FeedbackItems_Image (ImageId IS NOT NULL) and look
-- each row up in the primary key: it then holds a shared lock on the key of one index while it
-- waits for the row in the other, and a writer that deletes a feedback row takes the two in the
-- opposite order (the row, then its index keys) - a deadlock between this list and
-- usp_Feedback_Undo, seen in the tests of 011, and possible in the same way with the cascade of
-- usp_Images_Delete and with the retention of usp_Feedback_Add. IX_FeedbackItems_Project
-- (ProjectId, FeedbackId) INCLUDE (Outcome, ImageId, RetrainingId) covers the count, so with the
-- hint the statement locks keys of that one index only, one at a time. What the procedure
-- checks and returns is unchanged.
--
-- The feedback queue: 0 and one row per project that is not archived and has a Champion, by
-- name (ProjectId, Name, RetrainThreshold, PendingCount, IsDue); 1 no valid session.
ALTER PROCEDURE app.usp_Retraining_Queue_List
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

    -- No transaction; each statement reads one table (header), and each table through one
    -- index where a writer could otherwise close a circle (the count of feedback rows, below),
    -- so none holds a lock of one table or index while it waits for a row of another. The statements see successive moments; IsDue is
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

    -- Through IX_FeedbackItems_Project alone, which holds every column read here (the change of
    -- 011, see above): no lock of one index is held while a row of another is waited for.
    UPDATE x SET PendingCount = (SELECT COUNT(*)
                                 FROM dbo.FeedbackItems AS f WITH (FORCESEEK (IX_FeedbackItems_Project (ProjectId)))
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
   app: taking back a feedback (the user who gave it, or an Admin)
------------------------------------------------------------------------------------------ */

-- Takes back one feedback, named by its id and its inspection (docs/feedback.md). One row:
-- Status, StorageKey, FileKey, Format, MaskKey, PendingCount, RetrainThreshold. All but Status
-- are NULL unless Status is 0; StorageKey, FileKey and Format are set exactly when a picture was
-- removed from the dataset (the caller then deletes its files), MaskKey only if that picture had
-- a mask.
-- 0 done, or this undo had already been done and the caller is the user who did it or an Admin
-- (the same answer, nothing written); 1 no valid session; 2 a parameter is NULL; 4 no such
-- feedback (never given, another feedback of that inspection, or taken back and not this
-- caller's to hear about); 8 the feedback is another user's and the session is not an Admin's;
-- 6 archived; 5 a model may have learned from the picture (a re-training took it, or a training
-- run that succeeded started at or after the feedback), or the image named is not the
-- feedback's own picture; 7 a re-training of the project is running, a training run is live, or
-- a run that started at or after the feedback is still running.
CREATE PROCEDURE app.usp_Feedback_Undo
    @SessionToken binary(32),
    @InspectionId bigint,
    @FeedbackId   bigint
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
    DECLARE @TargetFeedbackId bigint = @FeedbackId;

    DECLARE @Now datetime2(3) = SYSUTCDATETIME();

    -- The lease time of 006: a running run whose lease was renewed in the last 60 seconds is live.
    DECLARE @LiveSince datetime2(3) = DATEADD(second, -60, @Now);

    DECLARE @ActorId int;
    EXEC internal.usp_Session_RequireUser @TokenHash, @Now, @ActorId OUTPUT;

    IF @ActorId IS NULL
    BEGIN
        SELECT CAST(1 AS tinyint) AS Status, CAST(NULL AS uniqueidentifier) AS StorageKey, CAST(NULL AS uniqueidentifier) AS FileKey,
               CAST(NULL AS varchar(4)) AS Format, CAST(NULL AS uniqueidentifier) AS MaskKey,
               CAST(NULL AS int) AS PendingCount, CAST(NULL AS int) AS RetrainThreshold;
        RETURN;
    END;

    IF @TargetInspectionId IS NULL OR @TargetFeedbackId IS NULL
    BEGIN
        SELECT CAST(2 AS tinyint) AS Status, CAST(NULL AS uniqueidentifier) AS StorageKey, CAST(NULL AS uniqueidentifier) AS FileKey,
               CAST(NULL AS varchar(4)) AS Format, CAST(NULL AS uniqueidentifier) AS MaskKey,
               CAST(NULL AS int) AS PendingCount, CAST(NULL AS int) AS RetrainThreshold;
        RETURN;
    END;

    -- The project of the feedback, without a lock (it never changes): the project row is locked
    -- first. When the feedback is gone, the project of its undo row; the feedback is looked for
    -- first, so an undo that commits between the two reads is seen by the second. NULL when
    -- there is neither (answered 4 below, after the session was checked again).
    -- Each of the two reads goes through one index that holds everything it needs (the primary
    -- key; UQ_FeedbackUndos_Feedback with its included columns): outside the project lock a read
    -- that held the key of one index while waiting for the row in another could close a circle
    -- with a writer that deletes the row (the row first, then its index keys).
    DECLARE @TargetId int;
    SELECT @TargetId = f.ProjectId
    FROM dbo.FeedbackItems AS f WITH (FORCESEEK (PK_FeedbackItems (FeedbackId)))
    WHERE f.FeedbackId = @TargetFeedbackId AND f.InspectionId = @TargetInspectionId;
    IF @TargetId IS NULL
        SELECT @TargetId = u.ProjectId
        FROM dbo.FeedbackUndos AS u WITH (FORCESEEK (UQ_FeedbackUndos_Feedback (FeedbackId)))
        WHERE u.FeedbackId = @TargetFeedbackId AND u.InspectionId = @TargetInspectionId;

    DECLARE @Status tinyint = NULL, @StillValid bit = 0, @IsAdmin bit = 0, @Archived bit, @Threshold int = NULL,
            @StorageKey uniqueidentifier = NULL, @FeedbackFound bit = 0, @Label varchar(6),
            @Outcome tinyint, @ImageId bigint = NULL, @RetrainingId bigint = NULL, @GivenBy int, @GivenAt datetime2(3),
            @ImageFound bit = 0, @FileKey uniqueidentifier = NULL, @Format varchar(4) = NULL,
            @MaskKey uniqueidentifier = NULL, @RetrainingRunning bit = 0, @RunningBeat datetime2(3) = NULL,
            @RunningStart datetime2(3) = NULL, @Learned bit = 0, @Boundary bigint = NULL, @Pending int = NULL,
            @UndoFound bit = 0, @UndoneBy int = NULL, @OutStorageKey uniqueidentifier = NULL;

    BEGIN TRY
        BEGIN TRANSACTION;

        -- Lock order (header): the project row first, held to the end. Feedback, undo rows,
        -- images, runs and re-trainings of the project change only under this lock.
        IF @TargetId IS NOT NULL
            SELECT @Archived = IsArchived, @StorageKey = StorageKey, @Threshold = RetrainThreshold
            FROM dbo.Projects WITH (UPDLOCK, HOLDLOCK)
            WHERE ProjectId = @TargetId;

        -- The session again, under the lock, with its role: it may have been revoked, its user
        -- deactivated or demoted.
        SELECT @StillValid = 1, @IsAdmin = CASE WHEN Role = 'Admin' THEN 1 ELSE 0 END
        FROM internal.tvf_ValidSession(@TokenHash, @Now)
        WHERE UserId = @ActorId;

        -- The feedback again, under the project lock: the one the caller named, by its id and
        -- its inspection, never "whatever feedback the inspection has now" (header).
        IF @TargetId IS NOT NULL
            SELECT @FeedbackFound = 1, @Label = f.Label, @Outcome = f.Outcome,
                   @ImageId = f.ImageId, @RetrainingId = f.RetrainingId, @GivenBy = f.UserId, @GivenAt = f.CreatedAt
            FROM dbo.FeedbackItems AS f WITH (UPDLOCK, FORCESEEK (PK_FeedbackItems (FeedbackId)))
            WHERE f.FeedbackId = @TargetFeedbackId AND f.InspectionId = @TargetInspectionId AND f.ProjectId = @TargetId;

        -- It is gone: the row of the undo that removed it, if it is still kept.
        IF @TargetId IS NOT NULL AND @FeedbackFound = 0
            SELECT @UndoFound = 1, @UndoneBy = u.UndoneByUserId, @OutStorageKey = u.StorageKey,
                   @FileKey = u.FileKey, @Format = u.Format, @MaskKey = u.MaskKey
            FROM dbo.FeedbackUndos AS u WITH (FORCESEEK (UQ_FeedbackUndos_Feedback (FeedbackId)))
            WHERE u.FeedbackId = @TargetFeedbackId AND u.InspectionId = @TargetInspectionId AND u.ProjectId = @TargetId;

        IF @StillValid = 0
            SET @Status = 1;
        ELSE IF @FeedbackFound = 0
        BEGIN
            IF @UndoFound = 1 AND (@UndoneBy = @ActorId OR @IsAdmin = 1)
            BEGIN
                -- This undo was already done, by this user (or the caller is an Admin): the same
                -- answer, and nothing is written. The keys only while no row uses them: a file
                -- that an image or an annotation refers to is never named for deletion.
                IF @FileKey IS NOT NULL
                   AND EXISTS (SELECT 1 FROM dbo.Images AS i WITH (FORCESEEK (UQ_Images_FileKey (FileKey))) WHERE i.FileKey = @FileKey)
                    SELECT @OutStorageKey = NULL, @FileKey = NULL, @Format = NULL, @MaskKey = NULL;

                IF @MaskKey IS NOT NULL
                   AND EXISTS (SELECT 1 FROM dbo.Annotations AS a WITH (FORCESEEK (UQ_Annotations_MaskKey (MaskKey))) WHERE a.MaskKey = @MaskKey)
                    SET @MaskKey = NULL;

                SELECT @Pending = COUNT(*)
                FROM dbo.FeedbackItems AS f WITH (FORCESEEK (IX_FeedbackItems_Project (ProjectId)))
                WHERE f.ProjectId = @TargetId AND f.Outcome = 1 AND f.ImageId IS NOT NULL AND f.RetrainingId IS NULL;

                SET @Status = 0;
            END
            ELSE
                SET @Status = 4;   -- no such feedback, or its undo is not this caller's to hear about
        END
        ELSE IF @GivenBy <> @ActorId AND @IsAdmin = 0
            SET @Status = 8;   -- not this user's feedback: nothing else is said about it
        ELSE IF @Archived = 1
            SET @Status = 6;
        ELSE IF @RetrainingId IS NOT NULL
            SET @Status = 5;   -- a re-training has used the picture
        ELSE
        BEGIN
            IF @ImageId IS NOT NULL
            BEGIN
                -- The picture this feedback added, and nothing else: an image of this project,
                -- from feedback, in the training part, created by usp_Feedback_Add together with
                -- the feedback row (the same user, the same instant).
                SELECT @ImageFound = 1, @FileKey = i.FileKey, @Format = i.Format
                FROM dbo.Images AS i WITH (UPDLOCK, HOLDLOCK, FORCESEEK (CX_Images_Project_Image (ProjectId, ImageId)))
                WHERE i.ProjectId = @TargetId AND i.ImageId = @ImageId
                  AND i.Source = 'feedback' AND i.Split = 'train'
                  AND i.CreatedByUserId = @GivenBy AND i.CreatedAt = @GivenAt;

                -- A training run on record that succeeded and started at or after the feedback
                -- was given: the picture was in the dataset it read (header, "Why this
                -- direction"). At most 50 runs and those of the 5 models: a short range.
                SELECT @Learned = 1
                WHERE EXISTS (SELECT 1
                              FROM dbo.TrainingRuns AS r WITH (FORCESEEK (IX_TrainingRuns_Project (ProjectId)))
                              WHERE r.ProjectId = @TargetId AND r.State = 'succeeded' AND r.StartedAt >= @GivenAt);

                -- A re-training of the project that has not ended (at most one: UQ_Retrainings_Running).
                SELECT @RetrainingRunning = 1
                FROM dbo.Retrainings AS r WITH (FORCESEEK (IX_Retrainings_Project (ProjectId)))
                WHERE r.ProjectId = @TargetId AND r.State = 'running';

                -- The running run of the project, if any (at most one: UQ_TrainingRuns_Running).
                SELECT @RunningBeat = r.HeartbeatAt, @RunningStart = r.StartedAt
                FROM dbo.TrainingRuns AS r WITH (FORCESEEK (IX_TrainingRuns_Project (ProjectId)))
                WHERE r.ProjectId = @TargetId AND r.State = 'running';

                IF @ImageFound = 0
                    SET @Status = 5;   -- not the feedback's own picture: nothing is deleted
                ELSE IF @Learned = 1
                    SET @Status = 5;   -- a model was trained on the picture
                -- The picture may be in use, or a run that read it may still become a model
                -- (a running run is completed whatever the age of its lease): nothing is written.
                ELSE IF @RetrainingRunning = 1 OR @RunningBeat > @LiveSince OR @RunningStart >= @GivenAt
                    SET @Status = 7;
            END;

            IF @Status IS NULL
            BEGIN
                IF @ImageId IS NOT NULL
                BEGIN
                    -- No HOLDLOCK: the annotation of this image changes only under the project
                    -- row held here (header), and a range lock would reach other projects' keys.
                    SELECT @MaskKey = MaskKey FROM dbo.Annotations WITH (UPDLOCK) WHERE ImageId = @ImageId;
                    DELETE FROM dbo.Annotations WHERE ImageId = @ImageId;
                    SET @OutStorageKey = @StorageKey;
                END;

                -- The feedback row before the image, so the cascade of FK_FeedbackItems_Images
                -- has nothing to change.
                DELETE FROM dbo.FeedbackItems WHERE FeedbackId = @TargetFeedbackId;

                -- The same predicate as the read above: this statement cannot delete a test
                -- picture or a picture that did not come from feedback.
                IF @ImageId IS NOT NULL
                    DELETE i
                    FROM dbo.Images AS i WITH (FORCESEEK (CX_Images_Project_Image (ProjectId, ImageId)))
                    WHERE i.ProjectId = @TargetId AND i.ImageId = @ImageId
                      AND i.Source = 'feedback' AND i.Split = 'train'
                      AND i.CreatedByUserId = @GivenBy AND i.CreatedAt = @GivenAt;

                -- The record, with the keys this call answers: the same call sent again reads
                -- them from here.
                INSERT INTO dbo.FeedbackUndos (ProjectId, FeedbackId, InspectionId, Label, Outcome, ImageId,
                                               StorageKey, FileKey, Format, MaskKey,
                                               GivenByUserId, GivenAt, UndoneByUserId, UndoneAt)
                VALUES (@TargetId, @TargetFeedbackId, @TargetInspectionId, @Label, @Outcome, @ImageId,
                        @OutStorageKey, @FileKey, @Format, @MaskKey,
                        @GivenBy, @GivenAt, @ActorId, @Now);

                -- Retention: the newest 1 000 undo rows of the project are kept. The boundary is
                -- the 1 000th newest; NULL while the project has fewer.
                SET @Boundary = (SELECT k.UndoId
                                 FROM dbo.FeedbackUndos AS k WITH (FORCESEEK (IX_FeedbackUndos_Project (ProjectId)))
                                 WHERE k.ProjectId = @TargetId
                                 ORDER BY k.UndoId DESC
                                 OFFSET 999 ROWS FETCH NEXT 1 ROWS ONLY);

                IF @Boundary IS NOT NULL
                    DELETE u
                    FROM dbo.FeedbackUndos AS u WITH (FORCESEEK (IX_FeedbackUndos_Project (ProjectId, UndoId)))
                    WHERE u.ProjectId = @TargetId AND u.UndoId < @Boundary;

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
        SELECT @Status AS Status, CAST(NULL AS uniqueidentifier) AS StorageKey, CAST(NULL AS uniqueidentifier) AS FileKey,
               CAST(NULL AS varchar(4)) AS Format, CAST(NULL AS uniqueidentifier) AS MaskKey,
               CAST(NULL AS int) AS PendingCount, CAST(NULL AS int) AS RetrainThreshold;
        RETURN;
    END;

    -- The files named here are deleted by the caller: no row refers to them.
    SELECT @Status AS Status, @OutStorageKey AS StorageKey, @FileKey AS FileKey, @Format AS Format, @MaskKey AS MaskKey,
           @Pending AS PendingCount, @Threshold AS RetrainThreshold;
END;
GO

INSERT INTO dbo.SchemaVersion (Version, Description) VALUES (11, N'Taking back a feedback given by mistake');
GO
