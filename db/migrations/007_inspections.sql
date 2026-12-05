/*
    Migration 007 - inspections: the results of the Champion model on the line, and their history.
    Contract: docs/inspectie.md, section "Baza de date (migrarea 007_inspections.sql)". Target:
    SQL Server 2019+ (Express). Requires migration 006.

    Runs in the current database. Batches are separated by GO on its own line; the runner
    (db/setup.ps1, test fixtures) executes all batches on one connection inside one
    transaction, so this file contains no BEGIN TRAN / COMMIT of its own. It applies on top of a
    database at version 6 that already holds data: there are no inspections yet. The only change
    to an existing table is one more unique constraint on dbo.DefectTypes (DefectTypeId,
    ProjectId), which every existing row satisfies (DefectTypeId alone is the primary key). The
    one existing procedure that changes is app.usp_Projects_SetRoi (end of this file): it also
    refuses a region change once the project has a model.

    Security model: unchanged from 001-006 (see their headers), with one difference that is the
    point of this step: the four procedures accept a valid session of ANY active user, Admin or
    Operator (an operator inspects and reads the history). They change no project, no dataset
    and no model; the only thing they write is an inspection row (and the session's LastSeenAt).
    - The session is checked by internal.usp_Session_RequireUser (new): the same rule as
      internal.usp_Session_RequireAdmin (internal.tvf_ValidSession: not revoked, not expired,
      not idle, the account active), without the role. The role and the user are never received
      from the client: the user of an inspection is the user of the session, set here.
      usp_Inspections_Add checks the session again inside its transaction, under its locks.
    - The token becomes its SHA2_256 hash in the first DECLAREs; the parameter appears in no
      other statement and in no function call (SQL Server keeps parameter values in plans).
      Every other parameter is copied into a local too; no statement uses a parameter.
    - No dynamic SQL. No OPTION (RECOMPILE). No procedure runs inside a caller's transaction
      (THROW 50002), as in 002. Each new procedure sets READ COMMITTED for itself: the lock
      reasoning below assumes it, and a caller's SET TRANSACTION ISOLATION LEVEL must not change it
      (the setting reverts when the procedure returns).
    - No new grant: the procedures are in schema app (GRANT EXECUTE ON SCHEMA::app TO
      licenta_app, 001); dbo.Inspections and the new helper in schema internal get no grant and
      are reached only through ownership chaining.
    - Bounded growth: dbo.Inspections gets rows only from usp_Inspections_Add, with a valid
      session, and keeps the newest 10 000 per project; the same call deletes the older ones and
      returns their keys, so that the application deletes their files.

    Validation. Every rule of the contract is checked twice: in usp_Inspections_Add (status 2) and
    by a constraint of dbo.Inspections, so that no row can break it whoever writes it:
    IsDefect = 1 exactly when DefectProbability >= Threshold; HasMask = 1 exactly when
    DefectPixels > 0; a defect type exactly for a DEFECT verdict with marked pixels (the ML
    server's rule, docs/api.md: the class with the largest predicted area, null at OK or when no
    pixel is marked), and of the same project (composite foreign key on (DefectTypeId,
    ProjectId)); the probabilities and scores in range (a float column cannot hold NaN or an
    infinity: SQL Server refuses such a value already in the call); the original name exactly for
    a folder image (a valid text of at most 260 characters, a file name without '\' or '/') and
    NULL for a camera frame. ModelKey and ModelVersion are never received: the procedure copies
    them from the project's current Champion, and refuses (4) a result computed by any other
    model. They have no foreign key: the history stays after the model is pruned.

    Check order of usp_Inspections_Add: authorization (1), values (2), the project exists and is
    not archived (3), the image key was not recorded yet (5), the model is the Champion (4), the
    defect class is a type of the project (2). 5 comes before 4: a retry of a call whose answer
    was lost (it was committed) is told that the inspection is already recorded, even if the
    Champion changed since.

    Lock order and why the procedures cannot deadlock.
    - usp_Inspections_Add takes, inside its transaction and FIRST, the update lock on the
      project's row (UPDLOCK, HOLDLOCK), like every procedure that writes a project's data
      (headers of 003 and 005). The Champion can change only under that lock
      (usp_TrainingRuns_Complete, usp_Models_SetChampion), so the Champion compared with
      @ModelKey is the Champion when the row is committed, and an Add and a champion change
      simply wait for each other on that row: neither holds anything the other one wants
      before it. Two Adds of one project are serialized there too (a check followed by an insert
      cannot be overtaken: the duplicate key, the retention).
    - After the project lock an Add reads (shared, statement-level) the session, the Champion
      through UQ_Models_Champion and the defect type through UQ_DefectTypes_Project_ClassIndex,
      all rows of its own project (FORCESEEK), then inserts its row (exclusive locks on the new
      keys of the three indexes of dbo.Inspections; no range lock: no statement on this table uses
      HOLDLOCK) and deletes its project's oldest rows, found through its own range of
      IX_Inspections_Project (FORCESEEK on that index, by name: a seek on the primary key would
      walk rows of every project). No procedure of 001-006 touches dbo.Inspections, and none
      holds an exclusive lock on dbo.Projects, dbo.Users or dbo.DefectTypes while it waits for a
      lock of this table, so an Add can wait for them but they never wait for an Add's rows.
    - Two Adds of different projects lock different project rows and different rows of
      dbo.Inspections. The one place where they can meet is the end of a range: a scan of
      project P's range in IX_Inspections_Project (the retention) may read the first key after it,
      which belongs to the next higher ProjectId, and the duplicate check by ImageKey may land on
      any key of UQ_Inspections_ImageKey. A wait at the end of a range always goes from a project
      to a higher ProjectId (the index is ordered by ProjectId), so such waits cannot close a
      circle; the duplicate check runs before the Add has inserted anything, holding only its own
      project's row, which no Add of another project ever wants. Two Adds with the same key in two
      projects: the second one's insert waits for the first one's key, then gets a unique-key
      error, which the procedure turns into status 5 (CATCH); it is never returned as an error.
    - usp_Inspections_List reads dbo.Inspections WITH (READPAST): it never waits for a row an Add
      is inserting or deleting, it skips it (such a row is either not committed yet or about to
      disappear; rows are never updated). It reads in two statements, the inspection rows into a
      table variable, then their project, user and defect type, so it holds no lock of
      dbo.Inspections while it reads the other tables, and there an Add holds only an update lock
      on the project's row, which a shared read does not wait for. A list therefore waits for
      nothing an Add holds and can be no part of a deadlock with one. What READPAST costs: a row
      whose Add has not committed yet is not listed, even when a newer one is (ids of different
      projects are not committed in order); the next list shows it.
    - usp_Inspection_Projects_List and usp_Inspection_Champion_Get run no transaction; every
      statement reads one table (or a table variable and one table), so none holds a lock while
      it waits for another.
*/

IF OBJECT_ID(N'dbo.SchemaVersion', N'U') IS NULL
    THROW 50000, N'Migration 007 requires migration 006, which has not been applied to this database.', 1;
IF NOT EXISTS (SELECT 1 FROM dbo.SchemaVersion WHERE Version = 6)
    THROW 50000, N'Migration 007 requires migration 006, which has not been applied to this database.', 1;
IF EXISTS (SELECT 1 FROM dbo.SchemaVersion WHERE Version >= 7)
    THROW 50000, N'Migration 007 has already been applied to this database.', 1;
GO

/* ------------------------------------------------------------------------------------------
   Tables
------------------------------------------------------------------------------------------ */

-- The target of FK_Inspections_DefectTypes: a defect type together with its project, so that an
-- inspection can only name a type of its own project.
ALTER TABLE dbo.DefectTypes ADD CONSTRAINT UQ_DefectTypes_Id_Project UNIQUE (DefectTypeId, ProjectId);
GO

CREATE TABLE dbo.Inspections
(
    InspectionId      bigint           NOT NULL IDENTITY(1, 1) CONSTRAINT PK_Inspections PRIMARY KEY,
    ProjectId         int              NOT NULL CONSTRAINT FK_Inspections_Projects REFERENCES dbo.Projects (ProjectId),
    -- The files projects/<project>/inspections/<ImageKey>.png (and .mask.png), chosen by the application.
    ImageKey          uniqueidentifier NOT NULL
                                       CONSTRAINT CK_Inspections_ImageKey CHECK (ImageKey <> '00000000-0000-0000-0000-000000000000'),
    HasMask           bit              NOT NULL,
    -- 1 = a file of a folder, 2 = a camera frame.
    Source            tinyint          NOT NULL CONSTRAINT CK_Inspections_Source CHECK (Source IN (1, 2)),
    OriginalName      nvarchar(260)    NULL,
    -- Copied by usp_Inspections_Add from the project's Champion. No foreign key: the history
    -- outlives the model.
    ModelKey          uniqueidentifier NOT NULL
                                       CONSTRAINT CK_Inspections_ModelKey CHECK (ModelKey <> '00000000-0000-0000-0000-000000000000'),
    ModelVersion      int              NOT NULL CONSTRAINT CK_Inspections_ModelVersion CHECK (ModelVersion >= 1),
    IsDefect          bit              NOT NULL,
    DefectProbability float            NOT NULL CONSTRAINT CK_Inspections_DefectProbability CHECK (DefectProbability BETWEEN 0 AND 1),
    Threshold         float            NOT NULL CONSTRAINT CK_Inspections_Threshold CHECK (Threshold BETWEEN 0 AND 1),
    DefectTypeId      int              NULL,
    PatchcoreScore    float            NOT NULL CONSTRAINT CK_Inspections_PatchcoreScore CHECK (PatchcoreScore >= 0),
    SegformerScore    float            NOT NULL CONSTRAINT CK_Inspections_SegformerScore CHECK (SegformerScore BETWEEN 0 AND 1),
    UnetppScore       float            NOT NULL CONSTRAINT CK_Inspections_UnetppScore CHECK (UnetppScore BETWEEN 0 AND 1),
    -- 512 x 512 = 262144.
    DefectPixels      int              NOT NULL CONSTRAINT CK_Inspections_DefectPixels CHECK (DefectPixels BETWEEN 0 AND 262144),
    -- The computation time reported by the ML server, at most 10 minutes.
    InferenceMs       int              NOT NULL CONSTRAINT CK_Inspections_InferenceMs CHECK (InferenceMs BETWEEN 0 AND 600000),
    UserId            int              NOT NULL CONSTRAINT FK_Inspections_Users REFERENCES dbo.Users (UserId),
    CreatedAt         datetime2(3)     NOT NULL,
    CONSTRAINT UQ_Inspections_ImageKey UNIQUE (ImageKey),
    -- A type of the same project (a NULL DefectTypeId is not checked, as for any foreign key).
    CONSTRAINT FK_Inspections_DefectTypes FOREIGN KEY (DefectTypeId, ProjectId) REFERENCES dbo.DefectTypes (DefectTypeId, ProjectId),
    -- The verdict is exactly "probability >= threshold".
    CONSTRAINT CK_Inspections_Verdict CHECK (
        (IsDefect = 1 AND DefectProbability >= Threshold) OR (IsDefect = 0 AND DefectProbability < Threshold)),
    -- A mask file exactly when at least one pixel is marked.
    CONSTRAINT CK_Inspections_Mask CHECK (
        (HasMask = 1 AND DefectPixels > 0) OR (HasMask = 0 AND DefectPixels = 0)),
    -- A defect type exactly for a DEFECT verdict with marked pixels.
    CONSTRAINT CK_Inspections_DefectType CHECK (
        (DefectTypeId IS NOT NULL AND IsDefect = 1 AND DefectPixels > 0)
        OR (DefectTypeId IS NULL AND (IsDefect = 0 OR DefectPixels = 0))),
    -- A file name (no folder) for a folder image, nothing for a camera frame. May start with a
    -- space, as a Windows file name can (same rule as dbo.Images.OriginalName).
    CONSTRAINT CK_Inspections_OriginalName CHECK (
        (Source = 1 AND internal.ufn_IsValidText(OriginalName, 260, 0) = 1
                    AND CHARINDEX(N'\', OriginalName) = 0 AND CHARINDEX(N'/', OriginalName) = 0)
        OR (Source = 2 AND OriginalName IS NULL))
);
GO
-- The history of a project, newest first (keyset paging), and the retention delete.
CREATE INDEX IX_Inspections_Project ON dbo.Inspections (ProjectId, InspectionId DESC);
GO

/* ------------------------------------------------------------------------------------------
   internal: a valid session of any active user
------------------------------------------------------------------------------------------ */

-- Sets @ActorId to the session's user if the session is valid (internal.tvf_ValidSession: not
-- revoked, not expired, not idle, the user active), whatever the role, and then touches
-- LastSeenAt; otherwise @ActorId is NULL and nothing is written. Takes the hash of the token,
-- never the token. Must be called outside any transaction (as internal.usp_Session_RequireAdmin).
CREATE PROCEDURE internal.usp_Session_RequireUser
    @TokenHash binary(32),
    @Now       datetime2(3),
    @ActorId   int OUTPUT
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    -- Parameters -> locals, as in the app procedures.
    DECLARE @Hash binary(32) = @TokenHash;
    DECLARE @At datetime2(3) = @Now;

    SET @ActorId = NULL;

    IF @@TRANCOUNT > 0
        THROW 50001, N'internal.usp_Session_RequireUser must run outside a transaction.', 1;

    DECLARE @UserId int, @SessionId bigint;
    SELECT @UserId = UserId, @SessionId = SessionId
    FROM internal.tvf_ValidSession(@Hash, @At);

    IF @UserId IS NULL
        RETURN;

    UPDATE dbo.Sessions SET LastSeenAt = @At WHERE SessionId = @SessionId;

    SET @ActorId = @UserId;
END;
GO

/* ------------------------------------------------------------------------------------------
   app: inspection (any role)
------------------------------------------------------------------------------------------ */

-- The projects an inspection can be run on, by name: 0 and the rows, 1 no valid session,
-- 2 @IncludeArchived is NULL. ChampionVersion / ChampionCreatedAt are NULL without a Champion.
CREATE PROCEDURE app.usp_Inspection_Projects_List
    @SessionToken    binary(32),
    @IncludeArchived bit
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
    DECLARE @All bit = @IncludeArchived;

    DECLARE @Now datetime2(3) = SYSUTCDATETIME();

    DECLARE @ActorId int;
    EXEC internal.usp_Session_RequireUser @TokenHash, @Now, @ActorId OUTPUT;

    IF @ActorId IS NULL
    BEGIN
        SELECT CAST(1 AS tinyint) AS Status;
        RETURN;
    END;

    IF @All IS NULL
    BEGIN
        SELECT CAST(2 AS tinyint) AS Status;
        RETURN;
    END;

    -- Two statements (header): the projects first, then their Champions, so that no statement
    -- holds a lock of one table while it waits for a row of the other.
    DECLARE @Projects TABLE (
        ProjectId  int              NOT NULL PRIMARY KEY,
        StorageKey uniqueidentifier NOT NULL,
        Name       nvarchar(100)    COLLATE Latin1_General_100_CI_AS NOT NULL,
        IsArchived bit              NOT NULL,
        RoiX       int              NULL,
        RoiY       int              NULL,
        RoiWidth   int              NULL,
        RoiHeight  int              NULL);

    INSERT INTO @Projects (ProjectId, StorageKey, Name, IsArchived, RoiX, RoiY, RoiWidth, RoiHeight)
    SELECT p.ProjectId, p.StorageKey, p.Name, p.IsArchived, p.RoiX, p.RoiY, p.RoiWidth, p.RoiHeight
    FROM dbo.Projects AS p
    WHERE @All = 1 OR p.IsArchived = 0;

    SELECT CAST(0 AS tinyint) AS Status;

    SELECT p.ProjectId, p.StorageKey, p.Name, p.IsArchived, p.RoiX, p.RoiY, p.RoiWidth, p.RoiHeight,
           m.Version AS ChampionVersion, m.CreatedAt AS ChampionCreatedAt
    FROM @Projects AS p
    LEFT JOIN dbo.Models AS m ON m.ProjectId = p.ProjectId AND m.State = 'champion'
    ORDER BY p.Name, p.ProjectId;
END;
GO

-- The Champion of a project and the project's defect types: 0 and two result sets (the model,
-- one row; every type, by ClassIndex), 1 no valid session, 2 the project does not exist or is
-- archived, 3 it has no Champion.
CREATE PROCEDURE app.usp_Inspection_Champion_Get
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

    DECLARE @ActorId int;
    EXEC internal.usp_Session_RequireUser @TokenHash, @Now, @ActorId OUTPUT;

    IF @ActorId IS NULL
    BEGIN
        SELECT CAST(1 AS tinyint) AS Status;
        RETURN;
    END;

    DECLARE @Usable bit = 0;
    SELECT @Usable = 1 FROM dbo.Projects WHERE ProjectId = @TargetId AND IsArchived = 0;

    IF @Usable = 0   -- also for a NULL @ProjectId
    BEGIN
        SELECT CAST(2 AS tinyint) AS Status;
        RETURN;
    END;

    -- Read once: the status must describe the row that is returned.
    DECLARE @Champion TABLE (
        ModelKey        uniqueidentifier NOT NULL,
        Version         int              NOT NULL,
        PatchcoreSha256 binary(32)       NOT NULL,
        SegformerSha256 binary(32)       NOT NULL,
        UnetppSha256    binary(32)       NOT NULL,
        MetaSha256      binary(32)       NOT NULL,
        PatchcoreSize   bigint           NOT NULL,
        SegformerSize   bigint           NOT NULL,
        UnetppSize      bigint           NOT NULL,
        MetaSize        bigint           NOT NULL,
        EngineVersion   varchar(20)      COLLATE Latin1_General_100_BIN2 NOT NULL,
        CreatedAt       datetime2(3)     NOT NULL);

    INSERT INTO @Champion
    SELECT m.ModelKey, m.Version, m.PatchcoreSha256, m.SegformerSha256, m.UnetppSha256, m.MetaSha256,
           m.PatchcoreSize, m.SegformerSize, m.UnetppSize, m.MetaSize, m.EngineVersion, m.CreatedAt
    FROM dbo.Models AS m
    WHERE m.ProjectId = @TargetId AND m.State = 'champion';

    IF NOT EXISTS (SELECT 1 FROM @Champion)
    BEGIN
        SELECT CAST(3 AS tinyint) AS Status;
        RETURN;
    END;

    SELECT CAST(0 AS tinyint) AS Status;

    SELECT ModelKey, Version, PatchcoreSha256, SegformerSha256, UnetppSha256, MetaSha256,
           PatchcoreSize, SegformerSize, UnetppSize, MetaSize, EngineVersion, CreatedAt
    FROM @Champion;

    SELECT d.DefectTypeId, d.ClassIndex, d.Name, d.IsActive
    FROM dbo.DefectTypes AS d
    WHERE d.ProjectId = @TargetId
    ORDER BY d.ClassIndex;
END;
GO

-- Records one inspection (docs/inspectie.md). The status row: Status, InspectionId, CreatedAt
-- (both NULL unless Status is 0). Only for 0, a second result set: ImageKey, HasMask of the
-- inspections the retention deleted (usually none).
CREATE PROCEDURE app.usp_Inspections_Add
    @SessionToken      binary(32),
    @ProjectId         int,
    @ImageKey          uniqueidentifier,
    @HasMask           bit,
    @Source            tinyint,
    @OriginalName      nvarchar(261),   -- one longer than the column (header of 003)
    @ModelKey          uniqueidentifier,
    @IsDefect          bit,
    @DefectProbability float,
    @Threshold         float,
    @DefectClassIndex  tinyint,
    @PatchcoreScore    float,
    @SegformerScore    float,
    @UnetppScore       float,
    @DefectPixels      int,
    @InferenceMs       int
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
    DECLARE @Key uniqueidentifier = @ImageKey;
    DECLARE @Mask bit = @HasMask;
    DECLARE @Src tinyint = @Source;
    DECLARE @Name nvarchar(261) = @OriginalName;
    DECLARE @ClientModel uniqueidentifier = @ModelKey;
    DECLARE @Defect bit = @IsDefect;
    DECLARE @Probability float = @DefectProbability;
    DECLARE @Limit float = @Threshold;
    DECLARE @Class tinyint = @DefectClassIndex;
    DECLARE @Patchcore float = @PatchcoreScore;
    DECLARE @Segformer float = @SegformerScore;
    DECLARE @Unetpp float = @UnetppScore;
    DECLARE @Pixels int = @DefectPixels;
    DECLARE @Ms int = @InferenceMs;

    DECLARE @Now datetime2(3) = SYSUTCDATETIME();

    DECLARE @ActorId int;
    EXEC internal.usp_Session_RequireUser @TokenHash, @Now, @ActorId OUTPUT;

    IF @ActorId IS NULL
    BEGIN
        SELECT CAST(1 AS tinyint) AS Status, CAST(NULL AS bigint) AS InspectionId, CAST(NULL AS datetime2(3)) AS CreatedAt;
        RETURN;
    END;

    -- The rules of the table (each one is also a constraint). Every nullable value is tested
    -- for NULL explicitly: a comparison with NULL is never true, so it would refuse nothing.
    IF @TargetId IS NULL
       OR @Key IS NULL OR @Key = '00000000-0000-0000-0000-000000000000'
       OR @Mask IS NULL
       OR @Src IS NULL OR @Src NOT IN (1, 2)
       OR (@Src = 1 AND (internal.ufn_IsValidText(@Name, 260, 0) = 0
                         OR CHARINDEX(N'\', @Name) > 0 OR CHARINDEX(N'/', @Name) > 0))
       OR (@Src = 2 AND @Name IS NOT NULL)
       OR @ClientModel IS NULL OR @ClientModel = '00000000-0000-0000-0000-000000000000'
       OR @Probability IS NULL OR @Probability < 0 OR @Probability > 1
       OR @Limit IS NULL OR @Limit < 0 OR @Limit > 1
       OR @Defect IS NULL OR @Defect <> CASE WHEN @Probability >= @Limit THEN 1 ELSE 0 END
       OR @Patchcore IS NULL OR @Patchcore < 0
       OR @Segformer IS NULL OR @Segformer < 0 OR @Segformer > 1
       OR @Unetpp IS NULL OR @Unetpp < 0 OR @Unetpp > 1
       OR @Pixels IS NULL OR @Pixels < 0 OR @Pixels > 262144
       OR @Mask <> CASE WHEN @Pixels > 0 THEN 1 ELSE 0 END
       OR @Ms IS NULL OR @Ms < 0 OR @Ms > 600000
       -- A defect class exactly for a DEFECT verdict with marked pixels.
       OR (@Class IS NOT NULL AND (@Class = 0 OR @Defect = 0 OR @Pixels = 0))
       OR (@Class IS NULL AND @Defect = 1 AND @Pixels > 0)
    BEGIN
        SELECT CAST(2 AS tinyint) AS Status, CAST(NULL AS bigint) AS InspectionId, CAST(NULL AS datetime2(3)) AS CreatedAt;
        RETURN;
    END;

    DECLARE @Status tinyint, @StillValid bit = 0, @Found bit = 0, @Archived bit, @KeyUsed bit = 0,
            @ChampionKey uniqueidentifier = NULL, @ChampionVersion int = NULL, @TypeId int = NULL,
            @NewId bigint = NULL, @CreatedAt datetime2(3) = NULL, @Boundary bigint = NULL;
    DECLARE @Removed TABLE (ImageKey uniqueidentifier NOT NULL, HasMask bit NOT NULL);

    BEGIN TRY
        BEGIN TRANSACTION;

        -- Lock order (header): the project row first, held to the end.
        SELECT @Found = 1, @Archived = IsArchived
        FROM dbo.Projects WITH (UPDLOCK, HOLDLOCK)
        WHERE ProjectId = @TargetId;

        -- The session again, under the lock: it may have been revoked or its user deactivated.
        SELECT @StillValid = 1
        FROM internal.tvf_ValidSession(@TokenHash, @Now)
        WHERE UserId = @ActorId;

        IF @StillValid = 0
            SET @Status = 1;
        ELSE IF @Found = 0 OR @Archived = 1
            SET @Status = 3;
        ELSE
        BEGIN
            -- An image key is recorded once, in any project. A race with an Add of another
            -- project is settled by the unique index (CATCH below).
            SELECT @KeyUsed = 1
            FROM dbo.Inspections AS i WITH (FORCESEEK (UQ_Inspections_ImageKey (ImageKey)))
            WHERE i.ImageKey = @Key;

            SELECT @ChampionKey = m.ModelKey, @ChampionVersion = m.Version
            FROM dbo.Models AS m WITH (FORCESEEK)
            WHERE m.ProjectId = @TargetId AND m.State = 'champion';

            IF @Class IS NOT NULL
                SELECT @TypeId = d.DefectTypeId
                FROM dbo.DefectTypes AS d WITH (FORCESEEK (UQ_DefectTypes_Project_ClassIndex (ProjectId, ClassIndex)))
                WHERE d.ProjectId = @TargetId AND d.ClassIndex = @Class;

            IF @KeyUsed = 1
                SET @Status = 5;
            ELSE IF @ChampionKey IS NULL OR @ChampionKey <> @ClientModel
                SET @Status = 4;
            ELSE IF @Class IS NOT NULL AND @TypeId IS NULL
                SET @Status = 2;
            ELSE
            BEGIN
                -- Read under the project lock, so CreatedAt grows with InspectionId within a project.
                SET @CreatedAt = SYSUTCDATETIME();

                INSERT INTO dbo.Inspections (ProjectId, ImageKey, HasMask, Source, OriginalName, ModelKey, ModelVersion,
                                             IsDefect, DefectProbability, Threshold, DefectTypeId,
                                             PatchcoreScore, SegformerScore, UnetppScore, DefectPixels, InferenceMs,
                                             UserId, CreatedAt)
                VALUES (@TargetId, @Key, @Mask, @Src, @Name, @ChampionKey, @ChampionVersion,
                        @Defect, @Probability, @Limit, @TypeId,
                        @Patchcore, @Segformer, @Unetpp, @Pixels, @Ms,
                        @ActorId, @CreatedAt);
                SET @NewId = CAST(SCOPE_IDENTITY() AS bigint);

                -- Retention: the newest 10 000 inspections of the project are kept. The
                -- boundary is the 10 000th newest; NULL while the project has fewer.
                SET @Boundary = (SELECT k.InspectionId
                                 FROM dbo.Inspections AS k WITH (FORCESEEK (IX_Inspections_Project (ProjectId)))
                                 WHERE k.ProjectId = @TargetId
                                 ORDER BY k.InspectionId DESC
                                 OFFSET 9999 ROWS FETCH NEXT 1 ROWS ONLY);

                IF @Boundary IS NOT NULL
                    DELETE i
                    OUTPUT deleted.ImageKey, deleted.HasMask INTO @Removed (ImageKey, HasMask)
                    FROM dbo.Inspections AS i WITH (FORCESEEK (IX_Inspections_Project (ProjectId, InspectionId)))
                    WHERE i.ProjectId = @TargetId AND i.InspectionId < @Boundary;

                SET @Status = 0;
            END;
        END;

        COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;

        -- 2601 / 2627: the only unique key a caller can collide on is UQ_Inspections_ImageKey (the
        -- primary key is an identity): an Add of another project recorded this key meanwhile.
        -- Everything of this call was rolled back; the answer is the contract's 5, not an error.
        IF ERROR_NUMBER() NOT IN (2601, 2627)
            THROW;

        SET @Status = 5;
    END CATCH;

    IF @Status <> 0
    BEGIN
        SELECT @Status AS Status, CAST(NULL AS bigint) AS InspectionId, CAST(NULL AS datetime2(3)) AS CreatedAt;
        RETURN;
    END;

    SELECT @Status AS Status, @NewId AS InspectionId, @CreatedAt AS CreatedAt;

    SELECT ImageKey, HasMask FROM @Removed;
END;
GO

-- The history, newest first: 0 and the rows, 1 no valid session, 2 invalid parameters.
-- Filters (NULL = any): project, verdict, source, CreatedAt in [@FromUtc, @ToUtc), and
-- InspectionId < @BeforeId (keyset paging). At most @Take (1-500) rows. Archived projects included.
CREATE PROCEDURE app.usp_Inspections_List
    @SessionToken binary(32),
    @ProjectId    int,
    @IsDefect     bit,
    @Source       tinyint,
    @FromUtc      datetime2(3),
    @ToUtc        datetime2(3),
    @BeforeId     bigint,
    @Take         int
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
    DECLARE @Defect bit = @IsDefect;
    DECLARE @Src tinyint = @Source;
    DECLARE @From datetime2(3) = @FromUtc;
    DECLARE @To datetime2(3) = @ToUtc;
    DECLARE @Before bigint = @BeforeId;
    DECLARE @Count int = @Take;

    DECLARE @Now datetime2(3) = SYSUTCDATETIME();

    DECLARE @ActorId int;
    EXEC internal.usp_Session_RequireUser @TokenHash, @Now, @ActorId OUTPUT;

    IF @ActorId IS NULL
    BEGIN
        SELECT CAST(1 AS tinyint) AS Status;
        RETURN;
    END;

    IF @Count IS NULL OR @Count < 1 OR @Count > 500
       OR @TargetId < 1
       OR @Src NOT IN (1, 2)
       OR @From > @To
       OR @Before < 1
    BEGIN
        SELECT CAST(2 AS tinyint) AS Status;
        RETURN;
    END;

    -- A seek bound instead of "@Before IS NULL OR ...".
    DECLARE @Upper bigint = ISNULL(@Before, 9223372036854775807);

    -- Statement 1 (header): the inspection rows only, READPAST: never waits for an Add.
    -- The columns keep the types and collations of dbo.Inspections.
    DECLARE @Rows TABLE (
        InspectionId      bigint           NOT NULL PRIMARY KEY,
        ProjectId         int              NOT NULL,
        ImageKey          uniqueidentifier NOT NULL,
        HasMask           bit              NOT NULL,
        Source            tinyint          NOT NULL,
        OriginalName      nvarchar(260)    COLLATE DATABASE_DEFAULT NULL,
        ModelKey          uniqueidentifier NOT NULL,
        ModelVersion      int              NOT NULL,
        IsDefect          bit              NOT NULL,
        DefectProbability float            NOT NULL,
        Threshold         float            NOT NULL,
        DefectTypeId      int              NULL,
        PatchcoreScore    float            NOT NULL,
        SegformerScore    float            NOT NULL,
        UnetppScore       float            NOT NULL,
        DefectPixels      int              NOT NULL,
        InferenceMs       int              NOT NULL,
        UserId            int              NOT NULL,
        CreatedAt         datetime2(3)     NOT NULL);

    IF @TargetId IS NULL
        INSERT INTO @Rows
        SELECT TOP (@Count)
               i.InspectionId, i.ProjectId, i.ImageKey, i.HasMask, i.Source, i.OriginalName, i.ModelKey, i.ModelVersion,
               i.IsDefect, i.DefectProbability, i.Threshold, i.DefectTypeId, i.PatchcoreScore, i.SegformerScore,
               i.UnetppScore, i.DefectPixels, i.InferenceMs, i.UserId, i.CreatedAt
        FROM dbo.Inspections AS i WITH (READPAST)
        WHERE i.InspectionId < @Upper
          AND (@Defect IS NULL OR i.IsDefect = @Defect)
          AND (@Src IS NULL OR i.Source = @Src)
          AND (@From IS NULL OR i.CreatedAt >= @From)
          AND (@To IS NULL OR i.CreatedAt < @To)
        ORDER BY i.InspectionId DESC;
    ELSE
        INSERT INTO @Rows
        SELECT TOP (@Count)
               i.InspectionId, i.ProjectId, i.ImageKey, i.HasMask, i.Source, i.OriginalName, i.ModelKey, i.ModelVersion,
               i.IsDefect, i.DefectProbability, i.Threshold, i.DefectTypeId, i.PatchcoreScore, i.SegformerScore,
               i.UnetppScore, i.DefectPixels, i.InferenceMs, i.UserId, i.CreatedAt
        FROM dbo.Inspections AS i WITH (READPAST)
        WHERE i.ProjectId = @TargetId
          AND i.InspectionId < @Upper
          AND (@Defect IS NULL OR i.IsDefect = @Defect)
          AND (@Src IS NULL OR i.Source = @Src)
          AND (@From IS NULL OR i.CreatedAt >= @From)
          AND (@To IS NULL OR i.CreatedAt < @To)
        ORDER BY i.InspectionId DESC;

    SELECT CAST(0 AS tinyint) AS Status;

    -- Statement 2: the names. Holds no lock of dbo.Inspections.
    SELECT r.InspectionId, r.ProjectId, r.ImageKey, r.HasMask, r.Source, r.OriginalName, r.ModelKey, r.ModelVersion,
           r.IsDefect, r.DefectProbability, r.Threshold, r.DefectTypeId, r.PatchcoreScore, r.SegformerScore,
           r.UnetppScore, r.DefectPixels, r.InferenceMs, r.UserId, r.CreatedAt,
           p.Name AS ProjectName, p.StorageKey, u.Username, d.Name AS DefectTypeName, d.ClassIndex AS DefectClassIndex
    FROM @Rows AS r
    JOIN dbo.Projects AS p ON p.ProjectId = r.ProjectId
    JOIN dbo.Users AS u ON u.UserId = r.UserId
    LEFT JOIN dbo.DefectTypes AS d ON d.DefectTypeId = r.DefectTypeId
    ORDER BY r.InspectionId DESC;
END;
GO

/* ------------------------------------------------------------------------------------------
   app.usp_Projects_SetRoi, re-created (its text of 003 is the current one: no later migration
   touched it). One more refusal, status 5 like "the project has images": the project has a
   model. A model learned the geometry of the working copies cut with the region of the day it was
   trained, and an inspection cuts new ones with the project's current region, so the region may
   not change once a model exists (a new region needs a project without images and without
   models). The check runs under the project's row lock, where usp_TrainingRuns_Complete (which
   inserts the model) also takes its first lock: no model can appear between the check and the
   update.
------------------------------------------------------------------------------------------ */

ALTER PROCEDURE app.usp_Projects_SetRoi
    @SessionToken binary(32),
    @ProjectId    int,
    @RoiX         int,
    @RoiY         int,
    @RoiWidth     int,
    @RoiHeight    int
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
    DECLARE @X int = @RoiX;
    DECLARE @Y int = @RoiY;
    DECLARE @W int = @RoiWidth;
    DECLARE @H int = @RoiHeight;

    DECLARE @Now datetime2(3) = SYSUTCDATETIME();

    DECLARE @ActorId int, @ActorKey varchar(50);
    EXEC internal.usp_Session_RequireAdmin @TokenHash, @Now, @ActorId OUTPUT, @ActorKey OUTPUT;

    IF @ActorId IS NULL
    BEGIN
        SELECT CAST(1 AS tinyint) AS Status;
        RETURN;
    END;

    -- All four NULL (no region) or all four set and inside the image; bigint: no overflow.
    DECLARE @NoRoi bit = CASE WHEN @X IS NULL AND @Y IS NULL AND @W IS NULL AND @H IS NULL THEN 1 ELSE 0 END;
    DECLARE @RoiOk bit = CASE
        WHEN @NoRoi = 1 THEN 1
        WHEN @X >= 0 AND @Y >= 0 AND @W >= 500 AND @H >= 500
         AND CAST(@X AS bigint) + @W <= 10000 AND CAST(@Y AS bigint) + @H <= 10000 THEN 1
        ELSE 0 END;

    IF @TargetId IS NULL OR @RoiOk = 0
    BEGIN
        SELECT CAST(2 AS tinyint) AS Status;
        RETURN;
    END;

    DECLARE @Status tinyint, @StillAdmin bit = 0, @Found bit = 0, @Archived bit,
            @CurX int, @CurY int, @CurW int, @CurH int, @HasImages bit = 0, @HasModels bit = 0;

    BEGIN TRY
        BEGIN TRANSACTION;

        -- Lock order (header): the project row first. usp_Images_Add and usp_TrainingRuns_Complete
        -- take the same lock, so no image and no model can be added between the checks below and
        -- the update.
        SELECT @Found = 1, @Archived = IsArchived, @CurX = RoiX, @CurY = RoiY, @CurW = RoiWidth, @CurH = RoiHeight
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
        -- The requested region is already the project's: done, nothing is written.
        ELSE IF (@NoRoi = 1 AND @CurX IS NULL)
                OR (@NoRoi = 0 AND @CurX = @X AND @CurY = @Y AND @CurW = @W AND @CurH = @H)
            SET @Status = 0;
        ELSE
        BEGIN
            -- The working copies of existing images were cut with the current region, and every
            -- model was trained on working copies cut with it.
            SELECT @HasImages = 1 WHERE EXISTS (SELECT 1 FROM dbo.Images WHERE ProjectId = @TargetId);
            SELECT @HasModels = 1 WHERE EXISTS (SELECT 1 FROM dbo.Models WHERE ProjectId = @TargetId);

            IF @HasImages = 1 OR @HasModels = 1
                SET @Status = 5;
            ELSE
            BEGIN
                UPDATE dbo.Projects
                SET RoiX = @X, RoiY = @Y, RoiWidth = @W, RoiHeight = @H, UpdatedAt = @Now
                WHERE ProjectId = @TargetId;
                SET @Status = 0;
            END;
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

-- No new grants: GRANT EXECUTE ON SCHEMA::app TO licenta_app (001) covers the procedures above;
-- dbo.Inspections and internal.usp_Session_RequireUser are reached only through ownership chaining.

INSERT INTO dbo.SchemaVersion (Version, Description) VALUES (7, N'Inspections: results of the Champion and their history');
GO
