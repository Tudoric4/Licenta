/*
    Migration 011 - taking back a feedback given by mistake.
    Contract: docs/feedback.md, sections "Decizii" and "Baza de date (migrarea 011)". Target:
    SQL Server 2019+ (Express). Requires migration 010.

    Runs in the current database. Batches are separated by GO on its own line; the runner
    (db/setup.ps1, test fixtures) executes all batches on one connection inside one
    transaction, so this file contains no BEGIN TRAN / COMMIT of its own. It applies on top of a
    database at version 10 that already holds data: no existing object and no row is changed.

    What it adds.

    1. dbo.FeedbackUndos: who took back which feedback, and when.
    2. app.usp_Feedback_Undo: removes the feedback of one inspection and, when that feedback
       added a picture to the dataset and the picture is still there, exactly that picture and
       its annotation. The inspection can then receive a feedback again (usp_Feedback_Add, 009,
       unchanged: it only asks whether a feedback row exists).

    The rules, all decided here from the session token (docs/feedback.md):
    - Who: the user who gave the feedback, or any active Admin. The role is read from the
      session (internal.tvf_ValidSession) under the locks, never received. Anyone else is
      answered 8 and learns nothing else about that feedback.
    - Until when: only while the confirmed picture has not been taken by a re-training
      (FeedbackItems.RetrainingId IS NULL; otherwise 5, for good: the model has learned from it
      and the correction belongs to an Admin, on the Dataset page) and the project has neither a
      running re-training nor a live training run (otherwise 7, for now: the ML server may be
      reading the picture). A feedback that has no picture in the dataset (Outcome 2 or 3, or a
      picture an Admin deleted since) is only a row: it is taken back whatever is running.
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
    - A picture a re-training has taken is never removed here, and neither is one a running
      training may be reading.
    - The undo is recorded: the feedback row is deleted and its audit row inserted in the same
      transaction, or neither.

    Security model: unchanged from 001-010 (see their headers).
    - Any active user may call the procedure (internal.usp_Session_RequireUser), as for
      usp_Feedback_Add; the session is checked again inside the transaction and under the locks,
      together with the role.
    - The session token becomes its SHA2_256 hash in a local variable in the first DECLARE and
      appears in no other statement and in no function call after that (SQL Server keeps
      parameter values in execution plans).
    - No dynamic SQL. No OPTION (RECOMPILE). Parameters are copied into locals in the first
      DECLAREs; no statement uses a parameter.
    - The procedure never runs inside a caller's transaction (THROW 50002), as in 002.
    - No new grant: the procedure is in schema app (GRANT EXECUTE ON SCHEMA::app TO licenta_app,
      001); the new table gets no grant and is reached only through ownership chaining.
    - Bounded growth. dbo.FeedbackUndos gets rows only from usp_Feedback_Undo, with a valid
      session, one for each feedback row really deleted, and keeps the newest 1 000 rows per
      project (the same call deletes older ones). A user who gives and takes back a feedback
      again and again leaves at most one feedback row and at most 1 000 audit rows.

    Check order (docs/feedback.md): authorization (1), input (2), no such feedback (4), not the
    owner (8), archived (6), used or not the feedback's own picture (5), a running re-training
    or a live training run (7).

    Lock order and why the procedure cannot deadlock: the rule of 003-009. The ProjectId of the
    feedback is read first without a lock (it never changes: a feedback belongs to the project
    of its inspection); then the project's row is locked (UPDLOCK, HOLDLOCK) and held to the
    end, and only then the feedback row, the image, the annotation, the re-trainings and the
    runs of that project are read or written. So an undo is serialized with every other writer
    of the project: a second undo of the same feedback (it answers 4), usp_Feedback_Add for the
    same inspection (it sees the inspection free only after the undo committed),
    usp_Retraining_Begin (it either took the picture first, and the undo answers 7 or 5, or
    counts the pending pictures without it), usp_Images_Delete (the undo then finds no image
    and removes the row only) and the start of a training run. Statements that find rows by
    ProjectId carry FORCESEEK on an index that starts with ProjectId; the feedback row is found
    through UQ_FeedbackItems_Inspection (one key) and the annotation through its primary key,
    both rows of this project. The cascade of FK_FeedbackItems_Images finds no row: the
    feedback row is deleted before the image.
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

-- One row for each feedback taken back: what it was, who had given it, who took it back.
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
    GivenByUserId  int          NOT NULL CONSTRAINT FK_FeedbackUndos_GivenBy REFERENCES dbo.Users (UserId),
    GivenAt        datetime2(3) NOT NULL,
    -- The session's user, written by usp_Feedback_Undo.
    UndoneByUserId int          NOT NULL CONSTRAINT FK_FeedbackUndos_UndoneBy REFERENCES dbo.Users (UserId),
    UndoneAt       datetime2(3) NOT NULL,
    -- Only a feedback that had added a picture can have one removed.
    CONSTRAINT CK_FeedbackUndos_Image CHECK (Outcome = 1 OR ImageId IS NULL)
);
GO
-- The undos of a project, newest first: the retention delete.
CREATE INDEX IX_FeedbackUndos_Project ON dbo.FeedbackUndos (ProjectId, UndoId DESC);
GO

/* ------------------------------------------------------------------------------------------
   app: taking back a feedback (the user who gave it, or an Admin)
------------------------------------------------------------------------------------------ */

-- Takes back the feedback of one inspection (docs/feedback.md). One row: Status, StorageKey,
-- FileKey, Format, MaskKey, PendingCount, RetrainThreshold. All but Status are NULL unless
-- Status is 0; StorageKey, FileKey and Format are set exactly when a picture was removed from
-- the dataset (the caller then deletes its files), MaskKey only if that picture had a mask.
-- 0 done, 1 no valid session, 2 @InspectionId NULL, 4 the inspection has no feedback, 8 the
-- feedback is another user's and the session is not an Admin's, 6 archived, 5 the picture was
-- used by a re-training (or the image named is not the feedback's own picture), 7 a
-- re-training of the project is running or a training run is live.
CREATE PROCEDURE app.usp_Feedback_Undo
    @SessionToken binary(32),
    @InspectionId bigint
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

    IF @TargetInspectionId IS NULL
    BEGIN
        SELECT CAST(2 AS tinyint) AS Status, CAST(NULL AS uniqueidentifier) AS StorageKey, CAST(NULL AS uniqueidentifier) AS FileKey,
               CAST(NULL AS varchar(4)) AS Format, CAST(NULL AS uniqueidentifier) AS MaskKey,
               CAST(NULL AS int) AS PendingCount, CAST(NULL AS int) AS RetrainThreshold;
        RETURN;
    END;

    -- The project of the feedback, without a lock (it never changes): the project row is locked
    -- first. NULL when the inspection has no feedback (answered 4 below, after the session was
    -- checked again).
    DECLARE @TargetId int;
    SELECT @TargetId = ProjectId FROM dbo.FeedbackItems WHERE InspectionId = @TargetInspectionId;

    DECLARE @Status tinyint = NULL, @StillValid bit = 0, @IsAdmin bit = 0, @Archived bit, @Threshold int = NULL,
            @StorageKey uniqueidentifier = NULL, @FeedbackFound bit = 0, @FeedbackId bigint, @Label varchar(6),
            @Outcome tinyint, @ImageId bigint = NULL, @RetrainingId bigint = NULL, @GivenBy int, @GivenAt datetime2(3),
            @ImageFound bit = 0, @FileKey uniqueidentifier = NULL, @Format varchar(4) = NULL,
            @MaskKey uniqueidentifier = NULL, @RetrainingRunning bit = 0, @RunningBeat datetime2(3) = NULL,
            @Boundary bigint = NULL, @Pending int = NULL;

    BEGIN TRY
        BEGIN TRANSACTION;

        -- Lock order (header): the project row first, held to the end. Feedback, images, runs
        -- and re-trainings of the project change only under this lock.
        IF @TargetId IS NOT NULL
            SELECT @Archived = IsArchived, @StorageKey = StorageKey, @Threshold = RetrainThreshold
            FROM dbo.Projects WITH (UPDLOCK, HOLDLOCK)
            WHERE ProjectId = @TargetId;

        -- The session again, under the lock, with its role: it may have been revoked, its user
        -- deactivated or demoted.
        SELECT @StillValid = 1, @IsAdmin = CASE WHEN Role = 'Admin' THEN 1 ELSE 0 END
        FROM internal.tvf_ValidSession(@TokenHash, @Now)
        WHERE UserId = @ActorId;

        -- The feedback again, under the project lock: another undo may have removed it.
        IF @TargetId IS NOT NULL
            SELECT @FeedbackFound = 1, @FeedbackId = f.FeedbackId, @Label = f.Label, @Outcome = f.Outcome,
                   @ImageId = f.ImageId, @RetrainingId = f.RetrainingId, @GivenBy = f.UserId, @GivenAt = f.CreatedAt
            FROM dbo.FeedbackItems AS f WITH (UPDLOCK, FORCESEEK (UQ_FeedbackItems_Inspection (InspectionId)))
            WHERE f.InspectionId = @TargetInspectionId AND f.ProjectId = @TargetId;

        IF @StillValid = 0
            SET @Status = 1;
        ELSE IF @FeedbackFound = 0
            SET @Status = 4;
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

                -- A re-training of the project that has not ended (at most one: UQ_Retrainings_Running).
                SELECT @RetrainingRunning = 1
                FROM dbo.Retrainings AS r WITH (FORCESEEK (IX_Retrainings_Project (ProjectId)))
                WHERE r.ProjectId = @TargetId AND r.State = 'running';

                -- The running run of the project, if any (at most one: UQ_TrainingRuns_Running).
                SELECT @RunningBeat = r.HeartbeatAt
                FROM dbo.TrainingRuns AS r WITH (FORCESEEK (IX_TrainingRuns_Project (ProjectId)))
                WHERE r.ProjectId = @TargetId AND r.State = 'running';

                IF @ImageFound = 0
                    SET @Status = 5;   -- not the feedback's own picture: nothing is deleted
                ELSE IF @RetrainingRunning = 1 OR @RunningBeat > @LiveSince
                    SET @Status = 7;   -- the picture may be in use: nothing is written
            END;

            IF @Status IS NULL
            BEGIN
                IF @ImageId IS NOT NULL
                BEGIN
                    SELECT @MaskKey = MaskKey FROM dbo.Annotations WITH (UPDLOCK, HOLDLOCK) WHERE ImageId = @ImageId;
                    DELETE FROM dbo.Annotations WHERE ImageId = @ImageId;
                END;

                -- The feedback row before the image, so the cascade of FK_FeedbackItems_Images
                -- has nothing to change.
                DELETE FROM dbo.FeedbackItems WHERE FeedbackId = @FeedbackId;

                -- The same predicate as the read above: this statement cannot delete a test
                -- picture or a picture that did not come from feedback.
                IF @ImageId IS NOT NULL
                    DELETE i
                    FROM dbo.Images AS i WITH (FORCESEEK (CX_Images_Project_Image (ProjectId, ImageId)))
                    WHERE i.ProjectId = @TargetId AND i.ImageId = @ImageId
                      AND i.Source = 'feedback' AND i.Split = 'train'
                      AND i.CreatedByUserId = @GivenBy AND i.CreatedAt = @GivenAt;

                INSERT INTO dbo.FeedbackUndos (ProjectId, FeedbackId, InspectionId, Label, Outcome, ImageId,
                                               GivenByUserId, GivenAt, UndoneByUserId, UndoneAt)
                VALUES (@TargetId, @FeedbackId, @TargetInspectionId, @Label, @Outcome, @ImageId,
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

    -- The files named here are deleted by the caller, now that no row refers to them.
    SELECT @Status AS Status,
           CASE WHEN @ImageId IS NOT NULL THEN @StorageKey END AS StorageKey,
           @FileKey AS FileKey, @Format AS Format, @MaskKey AS MaskKey,
           @Pending AS PendingCount, @Threshold AS RetrainThreshold;
END;
GO

INSERT INTO dbo.SchemaVersion (Version, Description) VALUES (11, N'Taking back a feedback given by mistake');
GO
