/*
    Migration 003 - projects, defect types, images and annotations (the dataset metadata).
    Contract: docs/dataset.md. Target: SQL Server 2019+ (Express). Requires migration 002.

    Runs in the current database. Batches are separated by GO on its own line; the runner
    (db/setup.ps1, test fixtures) executes all batches on one connection inside one
    transaction, so this file contains no BEGIN TRAN / COMMIT of its own.

    Security model: unchanged from 001 and 002 (see their headers).
    - The client is untrusted. Every procedure here requires a valid session with the Admin
      role, checked by internal.usp_Session_RequireAdmin from the session token; the role is
      never received from the client. Write procedures check again, inside their transaction and
      under their locks, that the caller is still an active Admin with a valid session.
    - The four new tables get no grant: licenta_app (EXECUTE on schema app only) reaches them
      only through ownership chaining. The new procedures are in schema app, so the existing
      GRANT EXECUTE ON SCHEMA::app TO licenta_app covers them; the new helpers in schema
      internal and the indexed view dbo.ImageGroupSplits get no grant.
    - No dynamic SQL. No OPTION (RECOMPILE).
    - Parameters never reach a query. Every app.* procedure copies its parameters into local
      variables in its first DECLAREs (the session token only as its SHA2_256 hash) and from
      then on uses only the locals.
    - No procedure runs inside a caller's transaction (SET IMPLICIT_TRANSACTIONS OFF, then
      THROW 50002 when @@TRANCOUNT > 0), for the reason given in the header of 002.
    - Nothing is written for a caller without a valid Admin session (beyond the rate-limited
      UnauthorizedCall row of usp_Session_RequireAdmin for a valid non-Admin session).

    Validation. Every rule of docs/dataset.md is checked twice: in the procedure (status 2) and
    in a CHECK constraint, so that no row can break it whatever writes it.
    - Text values with a fixed list (Format, Label, Source, Split) use a binary collation and
      DATALENGTH = LEN, which rejects trailing spaces that '=' and IN would ignore.
    - Names (project, defect type) must arrive already trimmed: the client trims, the database
      only refuses (internal.ufn_IsValidText). Their columns use Latin1_General_100_CI_AS, so the
      unique indexes make them unique without regard to case.
    - String parameters are declared one character longer than the column they fill. SQL Server
      silently truncates a value longer than its parameter, so a parameter exactly as long as
      the column would turn a name that is too long into a different, valid name; one extra
      character lets the procedure see that the value is too long and refuse it.

    Integrity of the fixed test set (docs/dataset.md, "Constrângeri care apără setul de test"):
    - No procedure changes Images.Split; it is written once, by usp_Images_Add.
    - CK_Images_FeedbackIsTrain: an image that came from operator feedback is never in test.
    - All images of one near-duplicate group (ProjectId, GroupKey) have the same Split.
      usp_Images_Add refuses (5) an image whose Split differs from its group's, and the indexed
      view dbo.ImageGroupSplits makes any second Split in a group impossible at the storage
      level (unique index on (ProjectId, GroupKey) over the distinct (group, Split) pairs).

    Lock order (docs/dataset.md, "Ordinea blocărilor"): a transaction that touches a project's
    data first takes an update lock, held to the end, on the project's row in dbo.Projects
    (UPDLOCK, HOLDLOCK; a key-range lock when the row does not exist), and only then reads or
    writes rows of dbo.DefectTypes, dbo.Images or dbo.Annotations. Every write of those tables
    goes through such a transaction, so all writes to one project are serialized on that row:
    a check followed by an insert (duplicate content, group Split, the 32-type limit, the next
    ClassIndex, "the project has images") cannot be overtaken by another call. Checks that are
    not scoped to one project (a project name, a FileKey, a MaskKey) additionally take
    UPDLOCK, HOLDLOCK on the unique index they check, after the project row, so two calls for the
    same key are serialized on that key range and the loser gets the contract status, never a
    unique-key error. Procedures that start from an image or a defect type read its ProjectId
    first without a lock (it never changes), then lock the project row and read the image or
    type again under the lock.
    The re-check of the caller's session inside the transaction only reads dbo.Sessions and
    dbo.Users (shared locks released at the end of the statement). The procedures of 001 and
    002 never touch the new tables, so they cannot form a cycle with these.
*/

IF OBJECT_ID(N'dbo.SchemaVersion', N'U') IS NULL
    THROW 50000, N'Migration 003 requires migration 002, which has not been applied to this database.', 1;
IF NOT EXISTS (SELECT 1 FROM dbo.SchemaVersion WHERE Version = 2)
    THROW 50000, N'Migration 003 requires migration 002, which has not been applied to this database.', 1;
IF EXISTS (SELECT 1 FROM dbo.SchemaVersion WHERE Version >= 3)
    THROW 50000, N'Migration 003 has already been applied to this database.', 1;
GO

/* ------------------------------------------------------------------------------------------
   internal: text validation, shared by the CHECK constraints and the procedures
------------------------------------------------------------------------------------------ */

-- 1 if @Text is 1..@MaxLength UTF-16 code units long (the unit of .NET string.Length), has no
-- control character (U+0000-U+001F, U+007F-U+009F: char.IsControl) and, when @MustBeTrimmed is
-- 1, neither starts nor ends with white space (the characters string.Trim() removes). NULL -> 0.
-- Expression-only: no query, so nothing passed in can be captured in a plan.
CREATE FUNCTION internal.ufn_IsValidText (@Text nvarchar(4000), @MaxLength int, @MustBeTrimmed bit)
RETURNS bit
WITH SCHEMABINDING
AS
BEGIN
    IF @Text IS NULL
        RETURN 0;

    -- DATALENGTH, not LEN: LEN ignores trailing spaces.
    DECLARE @Length int = DATALENGTH(@Text) / 2;
    IF @Length < 1 OR @Length > @MaxLength
        RETURN 0;

    DECLARE @I int = 1, @Code int;
    WHILE @I <= @Length
    BEGIN
        SET @Code = UNICODE(SUBSTRING(@Text, @I, 1));
        IF @Code <= 31 OR @Code BETWEEN 127 AND 159
            RETURN 0;
        SET @I += 1;
    END;

    IF @MustBeTrimmed = 1
    BEGIN
        -- char.IsWhiteSpace without the control characters already refused above.
        DECLARE @First int = UNICODE(LEFT(@Text, 1)), @Last int = UNICODE(RIGHT(@Text, 1));
        IF @First IN (32, 160, 5760, 8232, 8233, 8239, 8287, 12288) OR @First BETWEEN 8192 AND 8202
           OR @Last IN (32, 160, 5760, 8232, 8233, 8239, 8287, 12288) OR @Last BETWEEN 8192 AND 8202
            RETURN 0;
    END;

    RETURN 1;
END;
GO

/* ------------------------------------------------------------------------------------------
   Tables
------------------------------------------------------------------------------------------ */

CREATE TABLE dbo.Projects
(
    ProjectId       int              NOT NULL IDENTITY(1, 1) CONSTRAINT PK_Projects PRIMARY KEY,
    -- Case-insensitive collation: the unique index makes names unique without regard to case.
    Name            nvarchar(100)    COLLATE Latin1_General_100_CI_AS NOT NULL
                                     CONSTRAINT CK_Projects_Name CHECK (internal.ufn_IsValidText(Name, 100, 1) = 1),
    Description     nvarchar(500)    NULL
                                     CONSTRAINT CK_Projects_Description CHECK (Description IS NULL OR internal.ufn_IsValidText(Description, 500, 1) = 1),
    IsArchived      bit              NOT NULL CONSTRAINT DF_Projects_IsArchived DEFAULT (0),
    StorageKey      uniqueidentifier NOT NULL
                                     CONSTRAINT CK_Projects_StorageKey CHECK (StorageKey <> '00000000-0000-0000-0000-000000000000'),
    TestPercent     tinyint          NOT NULL CONSTRAINT CK_Projects_TestPercent CHECK (TestPercent BETWEEN 5 AND 50),
    RoiX            int              NULL,
    RoiY            int              NULL,
    RoiWidth        int              NULL,
    RoiHeight       int              NULL,
    CreatedByUserId int              NOT NULL CONSTRAINT FK_Projects_CreatedBy REFERENCES dbo.Users (UserId),
    CreatedAt       datetime2(3)     NOT NULL,
    UpdatedAt       datetime2(3)     NOT NULL,
    CONSTRAINT UQ_Projects_Name UNIQUE (Name),
    CONSTRAINT UQ_Projects_StorageKey UNIQUE (StorageKey),
    -- In ten-thousandths of the image side; all four NULL = no region of interest. bigint: no
    -- overflow for any int input.
    CONSTRAINT CK_Projects_Roi CHECK (
        (RoiX IS NULL AND RoiY IS NULL AND RoiWidth IS NULL AND RoiHeight IS NULL)
        OR (RoiX >= 0 AND RoiY >= 0 AND RoiWidth >= 500 AND RoiHeight >= 500
            AND CAST(RoiX AS bigint) + RoiWidth <= 10000
            AND CAST(RoiY AS bigint) + RoiHeight <= 10000))
);
GO

CREATE TABLE dbo.DefectTypes
(
    DefectTypeId int           NOT NULL IDENTITY(1, 1) CONSTRAINT PK_DefectTypes PRIMARY KEY,
    ProjectId    int           NOT NULL CONSTRAINT FK_DefectTypes_Projects REFERENCES dbo.Projects (ProjectId),
    -- The pixel value of this type in a mask; 0 is background. Assigned once, never reused:
    -- types are deactivated, never deleted.
    ClassIndex   tinyint       NOT NULL CONSTRAINT CK_DefectTypes_ClassIndex CHECK (ClassIndex BETWEEN 1 AND 255),
    Name         nvarchar(60)  COLLATE Latin1_General_100_CI_AS NOT NULL
                               CONSTRAINT CK_DefectTypes_Name CHECK (internal.ufn_IsValidText(Name, 60, 1) = 1),
    IsActive     bit           NOT NULL CONSTRAINT DF_DefectTypes_IsActive DEFAULT (1),
    CreatedAt    datetime2(3)  NOT NULL,
    CONSTRAINT UQ_DefectTypes_Project_ClassIndex UNIQUE (ProjectId, ClassIndex),
    CONSTRAINT UQ_DefectTypes_Project_Name UNIQUE (ProjectId, Name)
);
GO

CREATE TABLE dbo.Images
(
    ImageId         bigint           NOT NULL IDENTITY(1, 1) CONSTRAINT PK_Images PRIMARY KEY NONCLUSTERED,
    ProjectId       int              NOT NULL CONSTRAINT FK_Images_Projects REFERENCES dbo.Projects (ProjectId),
    FileKey         uniqueidentifier NOT NULL
                                     CONSTRAINT CK_Images_FileKey CHECK (FileKey <> '00000000-0000-0000-0000-000000000000'),
    Format          varchar(4)       COLLATE Latin1_General_100_BIN2 NOT NULL
                                     -- DATALENGTH = LEN rejects trailing spaces, which '=' and IN ignore.
                                     CONSTRAINT CK_Images_Format CHECK (Format IN ('jpg', 'png', 'bmp', 'webp') AND DATALENGTH(Format) = LEN(Format)),
    OriginalName    nvarchar(150)    NOT NULL
                                     -- Shown only; may start with a space (a valid Windows file name can).
                                     CONSTRAINT CK_Images_OriginalName CHECK (internal.ufn_IsValidText(OriginalName, 150, 0) = 1),
    Label           varchar(6)       COLLATE Latin1_General_100_BIN2 NOT NULL
                                     CONSTRAINT CK_Images_Label CHECK (Label IN ('ok', 'defect') AND DATALENGTH(Label) = LEN(Label)),
    Source          varchar(8)       COLLATE Latin1_General_100_BIN2 NOT NULL
                                     CONSTRAINT CK_Images_Source CHECK (Source IN ('file', 'camera', 'feedback') AND DATALENGTH(Source) = LEN(Source)),
    -- Written once, by usp_Images_Add; no procedure changes it.
    Split           varchar(5)       COLLATE Latin1_General_100_BIN2 NOT NULL
                                     CONSTRAINT CK_Images_Split CHECK (Split IN ('train', 'test') AND DATALENGTH(Split) = LEN(Split)),
    Sha256          binary(32)       NOT NULL,
    -- The bits of an unsigned 64-bit dHash, stored as a signed bigint.
    PerceptualHash  bigint           NOT NULL,
    GroupKey        uniqueidentifier NOT NULL
                                     CONSTRAINT CK_Images_GroupKey CHECK (GroupKey <> '00000000-0000-0000-0000-000000000000'),
    Width           int              NOT NULL CONSTRAINT CK_Images_Width CHECK (Width BETWEEN 16 AND 12000),
    Height          int              NOT NULL CONSTRAINT CK_Images_Height CHECK (Height BETWEEN 16 AND 12000),
    FileSize        bigint           NOT NULL CONSTRAINT CK_Images_FileSize CHECK (FileSize BETWEEN 1 AND 52428800),
    CreatedByUserId int              NOT NULL CONSTRAINT FK_Images_CreatedBy REFERENCES dbo.Users (UserId),
    CreatedAt       datetime2(3)     NOT NULL,
    CONSTRAINT CK_Images_Pixels CHECK (CAST(Width AS bigint) * Height <= 40000000),
    -- An image that came from operator feedback can never be in the test part.
    CONSTRAINT CK_Images_FeedbackIsTrain CHECK (Source <> 'feedback' OR Split = 'train'),
    CONSTRAINT UQ_Images_FileKey UNIQUE (FileKey),
    CONSTRAINT UQ_Images_Project_Sha256 UNIQUE (ProjectId, Sha256)
);
GO
-- The images of a project, in ImageId order, are one range: usp_Images_List (keyset paging) and
-- the per-project counts of usp_Projects_List read it without lookups.
CREATE UNIQUE CLUSTERED INDEX CX_Images_Project_Image ON dbo.Images (ProjectId, ImageId);
GO
CREATE INDEX IX_Images_Project_Group ON dbo.Images (ProjectId, GroupKey) INCLUDE (Split);
GO

-- One row per (group, Split) pair that has images. The second unique index allows a single
-- Split per group: no write, from any client, can put the same near-duplicate group in both the
-- training and the test part.
CREATE VIEW dbo.ImageGroupSplits
WITH SCHEMABINDING
AS
SELECT ProjectId, GroupKey, Split, COUNT_BIG(*) AS ImageCount
FROM dbo.Images
GROUP BY ProjectId, GroupKey, Split;
GO
CREATE UNIQUE CLUSTERED INDEX CX_ImageGroupSplits ON dbo.ImageGroupSplits (ProjectId, GroupKey, Split);
GO
CREATE UNIQUE INDEX UQ_ImageGroupSplits_Group ON dbo.ImageGroupSplits (ProjectId, GroupKey);
GO

CREATE TABLE dbo.Annotations
(
    ImageId         bigint           NOT NULL CONSTRAINT PK_Annotations PRIMARY KEY
                                     CONSTRAINT FK_Annotations_Images REFERENCES dbo.Images (ImageId),
    MaskKey         uniqueidentifier NOT NULL
                                     CONSTRAINT CK_Annotations_MaskKey CHECK (MaskKey <> '00000000-0000-0000-0000-000000000000'),
    MaskSha256      binary(32)       NOT NULL,
    -- 512 x 512 = 262144; an empty mask is never stored (usp_Annotations_Delete instead).
    DefectPixels    int              NOT NULL CONSTRAINT CK_Annotations_DefectPixels CHECK (DefectPixels BETWEEN 1 AND 262144),
    UpdatedByUserId int              NOT NULL CONSTRAINT FK_Annotations_UpdatedBy REFERENCES dbo.Users (UserId),
    UpdatedAt       datetime2(3)     NOT NULL,
    CONSTRAINT UQ_Annotations_MaskKey UNIQUE (MaskKey)
);
GO

/* ------------------------------------------------------------------------------------------
   app: projects (Admin only)
   Check order (docs/dataset.md): authorization (1), input (2), existence (4), archived (6),
   then duplicate (3) and conflict (5).
------------------------------------------------------------------------------------------ */

CREATE PROCEDURE app.usp_Projects_List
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
           c.ImageCount, c.OkCount, c.DefectCount, c.TestCount, c.AnnotatedCount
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

CREATE PROCEDURE app.usp_Projects_Create
    @SessionToken binary(32),
    @Name         nvarchar(101),   -- one longer than the column: see the header
    @Description  nvarchar(501),
    @TestPercent  tinyint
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
    DECLARE @NewName nvarchar(101) = @Name;
    DECLARE @NewDescription nvarchar(501) = @Description;
    DECLARE @NewTestPercent tinyint = @TestPercent;

    DECLARE @Now datetime2(3) = SYSUTCDATETIME();

    DECLARE @ActorId int, @ActorKey varchar(50);
    EXEC internal.usp_Session_RequireAdmin @TokenHash, @Now, @ActorId OUTPUT, @ActorKey OUTPUT;

    IF @ActorId IS NULL
    BEGIN
        SELECT CAST(1 AS tinyint) AS Status, CAST(NULL AS int) AS ProjectId, CAST(NULL AS uniqueidentifier) AS StorageKey;
        RETURN;
    END;

    IF internal.ufn_IsValidText(@NewName, 100, 1) = 0
       OR (@NewDescription IS NOT NULL AND internal.ufn_IsValidText(@NewDescription, 500, 1) = 0)
       OR @NewTestPercent IS NULL
       OR @NewTestPercent NOT BETWEEN 5 AND 50
    BEGIN
        SELECT CAST(2 AS tinyint) AS Status, CAST(NULL AS int) AS ProjectId, CAST(NULL AS uniqueidentifier) AS StorageKey;
        RETURN;
    END;

    DECLARE @Status tinyint, @ProjectId int = NULL, @StorageKey uniqueidentifier = NULL, @StillAdmin bit = 0;

    BEGIN TRY
        BEGIN TRANSACTION;

        -- There is no project row yet: the key range of the name in UQ_Projects_Name is locked
        -- (RangeS-U, exclusive between callers) until the insert, so two calls with the same
        -- name, in any case, cannot both insert.
        DECLARE @NameTaken bit = 0;
        SELECT @NameTaken = 1 FROM dbo.Projects WITH (UPDLOCK, HOLDLOCK) WHERE Name = @NewName;

        -- The caller is still an active Admin with a valid session.
        SELECT @StillAdmin = 1
        FROM internal.tvf_ValidSession(@TokenHash, @Now)
        WHERE UserId = @ActorId AND Role = 'Admin';

        IF @StillAdmin = 0
            SET @Status = 1;
        ELSE IF @NameTaken = 1
            SET @Status = 3;
        ELSE
        BEGIN
            SET @StorageKey = NEWID();
            INSERT INTO dbo.Projects (Name, Description, IsArchived, StorageKey, TestPercent,
                                      RoiX, RoiY, RoiWidth, RoiHeight, CreatedByUserId, CreatedAt, UpdatedAt)
            VALUES (@NewName, @NewDescription, 0, @StorageKey, @NewTestPercent,
                    NULL, NULL, NULL, NULL, @ActorId, @Now, @Now);
            SET @ProjectId = CAST(SCOPE_IDENTITY() AS int);
            SET @Status = 0;
        END;

        COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH;

    IF @Status <> 0
        SET @StorageKey = NULL;

    SELECT @Status AS Status, @ProjectId AS ProjectId, @StorageKey AS StorageKey;
END;
GO

CREATE PROCEDURE app.usp_Projects_Update
    @SessionToken binary(32),
    @ProjectId    int,
    @Name         nvarchar(101),   -- one longer than the column: see the header
    @Description  nvarchar(501)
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
    DECLARE @NewName nvarchar(101) = @Name;
    DECLARE @NewDescription nvarchar(501) = @Description;

    DECLARE @Now datetime2(3) = SYSUTCDATETIME();

    DECLARE @ActorId int, @ActorKey varchar(50);
    EXEC internal.usp_Session_RequireAdmin @TokenHash, @Now, @ActorId OUTPUT, @ActorKey OUTPUT;

    IF @ActorId IS NULL
    BEGIN
        SELECT CAST(1 AS tinyint) AS Status;
        RETURN;
    END;

    IF @TargetId IS NULL
       OR internal.ufn_IsValidText(@NewName, 100, 1) = 0
       OR (@NewDescription IS NOT NULL AND internal.ufn_IsValidText(@NewDescription, 500, 1) = 0)
    BEGIN
        SELECT CAST(2 AS tinyint) AS Status;
        RETURN;
    END;

    DECLARE @Status tinyint, @StillAdmin bit = 0, @Found bit = 0, @Archived bit,
            @CurrentName nvarchar(100), @CurrentDescription nvarchar(500), @NameTaken bit = 0;

    BEGIN TRY
        BEGIN TRANSACTION;

        -- Lock order (header): the project row first.
        SELECT @Found = 1, @Archived = IsArchived, @CurrentName = Name, @CurrentDescription = Description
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
        -- Same values (compared exactly: a change of case is a change): nothing is written.
        ELSE IF CAST(@CurrentName AS varbinary(200)) = CAST(@NewName AS varbinary(202))
                AND ((@CurrentDescription IS NULL AND @NewDescription IS NULL)
                     OR CAST(@CurrentDescription AS varbinary(1000)) = CAST(@NewDescription AS varbinary(1002)))
            SET @Status = 0;
        ELSE
        BEGIN
            -- Another project with this name, in any case. The key range stays locked until commit.
            SELECT @NameTaken = 1 FROM dbo.Projects WITH (UPDLOCK, HOLDLOCK)
            WHERE Name = @NewName AND ProjectId <> @TargetId;

            IF @NameTaken = 1
                SET @Status = 3;
            ELSE
            BEGIN
                UPDATE dbo.Projects
                SET Name = @NewName, Description = @NewDescription, UpdatedAt = @Now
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

CREATE PROCEDURE app.usp_Projects_SetArchived
    @SessionToken binary(32),
    @ProjectId    int,
    @IsArchived   bit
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
    DECLARE @NewArchived bit = @IsArchived;

    DECLARE @Now datetime2(3) = SYSUTCDATETIME();

    DECLARE @ActorId int, @ActorKey varchar(50);
    EXEC internal.usp_Session_RequireAdmin @TokenHash, @Now, @ActorId OUTPUT, @ActorKey OUTPUT;

    IF @ActorId IS NULL
    BEGIN
        SELECT CAST(1 AS tinyint) AS Status;
        RETURN;
    END;

    IF @TargetId IS NULL OR @NewArchived IS NULL
    BEGIN
        SELECT CAST(2 AS tinyint) AS Status;
        RETURN;
    END;

    DECLARE @Status tinyint, @StillAdmin bit = 0, @Found bit = 0, @Archived bit;

    BEGIN TRY
        BEGIN TRANSACTION;

        SELECT @Found = 1, @Archived = IsArchived
        FROM dbo.Projects WITH (UPDLOCK, HOLDLOCK)
        WHERE ProjectId = @TargetId;

        SELECT @StillAdmin = 1
        FROM internal.tvf_ValidSession(@TokenHash, @Now)
        WHERE UserId = @ActorId AND Role = 'Admin';

        IF @StillAdmin = 0
            SET @Status = 1;
        ELSE IF @Found = 0
            SET @Status = 4;
        ELSE IF @Archived = @NewArchived
            SET @Status = 0;   -- already so: nothing is written (and never 6: archiving is the one change allowed)
        ELSE
        BEGIN
            UPDATE dbo.Projects SET IsArchived = @NewArchived, UpdatedAt = @Now WHERE ProjectId = @TargetId;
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

CREATE PROCEDURE app.usp_Projects_SetRoi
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
            @CurX int, @CurY int, @CurW int, @CurH int, @HasImages bit = 0;

    BEGIN TRY
        BEGIN TRANSACTION;

        -- Lock order (header): the project row first. usp_Images_Add takes the same lock, so no
        -- image can be added between the check below and the update.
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
            -- The working copies of existing images were cut with the current region.
            SELECT @HasImages = 1 WHERE EXISTS (SELECT 1 FROM dbo.Images WHERE ProjectId = @TargetId);

            IF @HasImages = 1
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

/* ------------------------------------------------------------------------------------------
   app: defect types (Admin only)
------------------------------------------------------------------------------------------ */

CREATE PROCEDURE app.usp_DefectTypes_List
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

    SELECT DefectTypeId, ProjectId, ClassIndex, Name, IsActive
    FROM dbo.DefectTypes
    WHERE ProjectId = @TargetId
    ORDER BY ClassIndex;
END;
GO

CREATE PROCEDURE app.usp_DefectTypes_Add
    @SessionToken binary(32),
    @ProjectId    int,
    @Name         nvarchar(61)   -- one longer than the column: see the header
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
    DECLARE @NewName nvarchar(61) = @Name;

    DECLARE @Now datetime2(3) = SYSUTCDATETIME();

    DECLARE @ActorId int, @ActorKey varchar(50);
    EXEC internal.usp_Session_RequireAdmin @TokenHash, @Now, @ActorId OUTPUT, @ActorKey OUTPUT;

    IF @ActorId IS NULL
    BEGIN
        SELECT CAST(1 AS tinyint) AS Status, CAST(NULL AS int) AS DefectTypeId, CAST(NULL AS tinyint) AS ClassIndex;
        RETURN;
    END;

    IF @TargetId IS NULL OR internal.ufn_IsValidText(@NewName, 60, 1) = 0
    BEGIN
        SELECT CAST(2 AS tinyint) AS Status, CAST(NULL AS int) AS DefectTypeId, CAST(NULL AS tinyint) AS ClassIndex;
        RETURN;
    END;

    DECLARE @Status tinyint, @StillAdmin bit = 0, @Found bit = 0, @Archived bit, @NameTaken bit = 0,
            @TypeCount int, @MaxIndex int, @DefectTypeId int = NULL, @ClassIndex tinyint = NULL;

    BEGIN TRY
        BEGIN TRANSACTION;

        -- Lock order (header): the project row first. Every add to this project waits here, so
        -- the count, the next ClassIndex and the name check below cannot be overtaken.
        SELECT @Found = 1, @Archived = IsArchived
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
            SELECT @NameTaken = 1 FROM dbo.DefectTypes WITH (UPDLOCK, HOLDLOCK)
            WHERE ProjectId = @TargetId AND Name = @NewName;

            -- Deactivated types count too: they are never deleted and their index is never reused.
            SELECT @TypeCount = COUNT(*), @MaxIndex = MAX(ClassIndex)
            FROM dbo.DefectTypes WITH (UPDLOCK, HOLDLOCK)
            WHERE ProjectId = @TargetId;

            IF @NameTaken = 1
                SET @Status = 3;
            ELSE IF @TypeCount >= 32
                SET @Status = 5;
            ELSE
            BEGIN
                SET @ClassIndex = CAST(ISNULL(@MaxIndex, 0) + 1 AS tinyint);
                INSERT INTO dbo.DefectTypes (ProjectId, ClassIndex, Name, IsActive, CreatedAt)
                VALUES (@TargetId, @ClassIndex, @NewName, 1, @Now);
                SET @DefectTypeId = CAST(SCOPE_IDENTITY() AS int);
                SET @Status = 0;
            END;
        END;

        COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH;

    SELECT @Status AS Status, @DefectTypeId AS DefectTypeId, @ClassIndex AS ClassIndex;
END;
GO

CREATE PROCEDURE app.usp_DefectTypes_Update
    @SessionToken binary(32),
    @DefectTypeId int,
    @Name         nvarchar(61),   -- one longer than the column: see the header
    @IsActive     bit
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
    DECLARE @TypeId int = @DefectTypeId;
    DECLARE @NewName nvarchar(61) = @Name;
    DECLARE @NewActive bit = @IsActive;

    DECLARE @Now datetime2(3) = SYSUTCDATETIME();

    DECLARE @ActorId int, @ActorKey varchar(50);
    EXEC internal.usp_Session_RequireAdmin @TokenHash, @Now, @ActorId OUTPUT, @ActorKey OUTPUT;

    IF @ActorId IS NULL
    BEGIN
        SELECT CAST(1 AS tinyint) AS Status;
        RETURN;
    END;

    IF @TypeId IS NULL OR @NewActive IS NULL OR internal.ufn_IsValidText(@NewName, 60, 1) = 0
    BEGIN
        SELECT CAST(2 AS tinyint) AS Status;
        RETURN;
    END;

    -- The project of the type, read without a lock (it never changes), so that the project row
    -- can be locked first (lock order, see the header).
    DECLARE @TargetId int;
    SELECT @TargetId = ProjectId FROM dbo.DefectTypes WHERE DefectTypeId = @TypeId;

    IF @TargetId IS NULL
    BEGIN
        SELECT CAST(4 AS tinyint) AS Status;
        RETURN;
    END;

    DECLARE @Status tinyint, @StillAdmin bit = 0, @Archived bit, @TypeFound bit = 0,
            @CurrentName nvarchar(60), @CurrentActive bit, @NameTaken bit = 0;

    BEGIN TRY
        BEGIN TRANSACTION;

        SELECT @Archived = IsArchived
        FROM dbo.Projects WITH (UPDLOCK, HOLDLOCK)
        WHERE ProjectId = @TargetId;

        SELECT @TypeFound = 1, @CurrentName = Name, @CurrentActive = IsActive
        FROM dbo.DefectTypes WITH (UPDLOCK, HOLDLOCK)
        WHERE DefectTypeId = @TypeId AND ProjectId = @TargetId;

        SELECT @StillAdmin = 1
        FROM internal.tvf_ValidSession(@TokenHash, @Now)
        WHERE UserId = @ActorId AND Role = 'Admin';

        IF @StillAdmin = 0
            SET @Status = 1;
        ELSE IF @TypeFound = 0
            SET @Status = 4;
        ELSE IF @Archived = 1
            SET @Status = 6;
        -- Same values (the name compared exactly): nothing is written.
        ELSE IF CAST(@CurrentName AS varbinary(120)) = CAST(@NewName AS varbinary(122)) AND @CurrentActive = @NewActive
            SET @Status = 0;
        ELSE
        BEGIN
            SELECT @NameTaken = 1 FROM dbo.DefectTypes WITH (UPDLOCK, HOLDLOCK)
            WHERE ProjectId = @TargetId AND Name = @NewName AND DefectTypeId <> @TypeId;

            IF @NameTaken = 1
                SET @Status = 3;
            ELSE
            BEGIN
                -- ClassIndex never changes: it is the value of this type's pixels in the masks.
                UPDATE dbo.DefectTypes SET Name = @NewName, IsActive = @NewActive WHERE DefectTypeId = @TypeId;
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

/* ------------------------------------------------------------------------------------------
   app: images (Admin only)
------------------------------------------------------------------------------------------ */

CREATE PROCEDURE app.usp_Images_List
    @SessionToken binary(32),
    @ProjectId    int,
    @AfterImageId bigint,
    @PageSize     int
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
    DECLARE @After bigint = @AfterImageId;
    DECLARE @PageSizeLocal int = @PageSize;

    DECLARE @Now datetime2(3) = SYSUTCDATETIME();

    DECLARE @ActorId int, @ActorKey varchar(50);
    EXEC internal.usp_Session_RequireAdmin @TokenHash, @Now, @ActorId OUTPUT, @ActorKey OUTPUT;

    IF @ActorId IS NULL
    BEGIN
        SELECT CAST(1 AS tinyint) AS Status;
        RETURN;
    END;

    -- The first page starts after id 0; identities start at 1.
    IF @TargetId IS NULL OR @After IS NULL OR @After < 0
       OR @PageSizeLocal IS NULL OR @PageSizeLocal NOT BETWEEN 1 AND 500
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

    -- Keyset paging: one seek into CX_Images_Project_Image per page, whatever the page number.
    SELECT TOP (@PageSizeLocal)
           i.ImageId, i.ProjectId, i.FileKey, i.Format, i.OriginalName, i.Label, i.Source, i.Split,
           i.Sha256, i.PerceptualHash, i.GroupKey, i.Width, i.Height, i.CreatedAt,
           a.MaskKey, a.DefectPixels
    FROM dbo.Images AS i
    LEFT JOIN dbo.Annotations AS a ON a.ImageId = i.ImageId
    WHERE i.ProjectId = @TargetId AND i.ImageId > @After
    ORDER BY i.ImageId;
END;
GO

CREATE PROCEDURE app.usp_Images_Add
    @SessionToken   binary(32),
    @ProjectId      int,
    @FileKey        uniqueidentifier,
    @Format         varchar(5),      -- each text parameter is one longer than its column: see the header
    @OriginalName   nvarchar(151),
    @Label          varchar(7),
    @Source         varchar(9),
    @Split          varchar(6),
    @Sha256         binary(32),
    @PerceptualHash bigint,
    @GroupKey       uniqueidentifier,
    @Width          int,
    @Height         int,
    @FileSize       bigint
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
    DECLARE @NewFileKey uniqueidentifier = @FileKey;
    DECLARE @NewFormat varchar(5) = @Format;
    DECLARE @NewOriginalName nvarchar(151) = @OriginalName;
    DECLARE @NewLabel varchar(7) = @Label;
    DECLARE @NewSource varchar(9) = @Source;
    DECLARE @NewSplit varchar(6) = @Split;
    DECLARE @NewSha256 binary(32) = @Sha256;
    DECLARE @NewPerceptualHash bigint = @PerceptualHash;
    DECLARE @NewGroupKey uniqueidentifier = @GroupKey;
    DECLARE @NewWidth int = @Width;
    DECLARE @NewHeight int = @Height;
    DECLARE @NewFileSize bigint = @FileSize;

    DECLARE @Now datetime2(3) = SYSUTCDATETIME();

    DECLARE @ActorId int, @ActorKey varchar(50);
    EXEC internal.usp_Session_RequireAdmin @TokenHash, @Now, @ActorId OUTPUT, @ActorKey OUTPUT;

    IF @ActorId IS NULL
    BEGIN
        SELECT CAST(1 AS tinyint) AS Status, CAST(NULL AS bigint) AS ImageId;
        RETURN;
    END;

    -- Exact values only: binary comparison, and DATALENGTH = LEN rejects trailing spaces.
    -- Source 'feedback' is refused here: feedback images get their own procedure (step 8).
    IF @TargetId IS NULL
       OR @NewFileKey IS NULL OR @NewFileKey = '00000000-0000-0000-0000-000000000000'
       OR @NewFormat IS NULL OR @NewFormat COLLATE Latin1_General_100_BIN2 NOT IN ('jpg', 'png', 'bmp', 'webp')
       OR DATALENGTH(@NewFormat) <> LEN(@NewFormat)
       OR internal.ufn_IsValidText(@NewOriginalName, 150, 0) = 0
       OR @NewLabel IS NULL OR @NewLabel COLLATE Latin1_General_100_BIN2 NOT IN ('ok', 'defect')
       OR DATALENGTH(@NewLabel) <> LEN(@NewLabel)
       OR @NewSource IS NULL OR @NewSource COLLATE Latin1_General_100_BIN2 NOT IN ('file', 'camera')
       OR DATALENGTH(@NewSource) <> LEN(@NewSource)
       OR @NewSplit IS NULL OR @NewSplit COLLATE Latin1_General_100_BIN2 NOT IN ('train', 'test')
       OR DATALENGTH(@NewSplit) <> LEN(@NewSplit)
       OR @NewSha256 IS NULL
       OR @NewPerceptualHash IS NULL
       OR @NewGroupKey IS NULL OR @NewGroupKey = '00000000-0000-0000-0000-000000000000'
       OR @NewWidth IS NULL OR @NewWidth NOT BETWEEN 16 AND 12000
       OR @NewHeight IS NULL OR @NewHeight NOT BETWEEN 16 AND 12000
       OR CAST(@NewWidth AS bigint) * @NewHeight > 40000000
       OR @NewFileSize IS NULL OR @NewFileSize NOT BETWEEN 1 AND 52428800
    BEGIN
        SELECT CAST(2 AS tinyint) AS Status, CAST(NULL AS bigint) AS ImageId;
        RETURN;
    END;

    DECLARE @Status tinyint, @StillAdmin bit = 0, @Found bit = 0, @Archived bit,
            @FileKeyUsed bit = 0, @SameContent bit = 0, @OtherSplit bit = 0, @ImageId bigint = NULL;

    BEGIN TRY
        BEGIN TRANSACTION;

        -- Lock order (header): the project row first. Every add to this project waits here, so
        -- the content and group checks below cannot be overtaken.
        SELECT @Found = 1, @Archived = IsArchived
        FROM dbo.Projects WITH (UPDLOCK, HOLDLOCK)
        WHERE ProjectId = @TargetId;

        -- FileKey is unique across projects: its key range is locked too, after the project.
        SELECT @FileKeyUsed = 1 FROM dbo.Images WITH (UPDLOCK, HOLDLOCK) WHERE FileKey = @NewFileKey;

        SELECT @StillAdmin = 1
        FROM internal.tvf_ValidSession(@TokenHash, @Now)
        WHERE UserId = @ActorId AND Role = 'Admin';

        IF @StillAdmin = 0
            SET @Status = 1;
        ELSE IF @FileKeyUsed = 1
            SET @Status = 2;   -- the client generates random keys: a collision is not a normal case
        ELSE IF @Found = 0
            SET @Status = 4;
        ELSE IF @Archived = 1
            SET @Status = 6;
        ELSE
        BEGIN
            SELECT @SameContent = 1 FROM dbo.Images WITH (UPDLOCK, HOLDLOCK)
            WHERE ProjectId = @TargetId AND Sha256 = @NewSha256;

            -- Every image of a near-duplicate group is on the same side.
            SELECT @OtherSplit = 1 WHERE EXISTS (
                SELECT 1 FROM dbo.Images WITH (UPDLOCK, HOLDLOCK)
                WHERE ProjectId = @TargetId AND GroupKey = @NewGroupKey AND Split <> @NewSplit);

            IF @SameContent = 1
                SET @Status = 3;
            ELSE IF @OtherSplit = 1
                SET @Status = 5;
            ELSE
            BEGIN
                INSERT INTO dbo.Images (ProjectId, FileKey, Format, OriginalName, Label, Source, Split,
                                        Sha256, PerceptualHash, GroupKey, Width, Height, FileSize,
                                        CreatedByUserId, CreatedAt)
                VALUES (@TargetId, @NewFileKey, @NewFormat, @NewOriginalName, @NewLabel, @NewSource, @NewSplit,
                        @NewSha256, @NewPerceptualHash, @NewGroupKey, @NewWidth, @NewHeight, @NewFileSize,
                        @ActorId, @Now);
                SET @ImageId = CAST(SCOPE_IDENTITY() AS bigint);
                SET @Status = 0;
            END;
        END;

        COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH;

    SELECT @Status AS Status, @ImageId AS ImageId;
END;
GO

CREATE PROCEDURE app.usp_Images_SetLabel
    @SessionToken binary(32),
    @ImageId      bigint,
    @Label        varchar(7)   -- one longer than the column: see the header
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
    DECLARE @TargetImageId bigint = @ImageId;
    DECLARE @NewLabel varchar(7) = @Label;

    DECLARE @Now datetime2(3) = SYSUTCDATETIME();

    DECLARE @ActorId int, @ActorKey varchar(50);
    EXEC internal.usp_Session_RequireAdmin @TokenHash, @Now, @ActorId OUTPUT, @ActorKey OUTPUT;

    IF @ActorId IS NULL
    BEGIN
        SELECT CAST(1 AS tinyint) AS Status, CAST(NULL AS uniqueidentifier) AS MaskKey;
        RETURN;
    END;

    IF @TargetImageId IS NULL
       OR @NewLabel IS NULL OR @NewLabel COLLATE Latin1_General_100_BIN2 NOT IN ('ok', 'defect')
       OR DATALENGTH(@NewLabel) <> LEN(@NewLabel)
    BEGIN
        SELECT CAST(2 AS tinyint) AS Status, CAST(NULL AS uniqueidentifier) AS MaskKey;
        RETURN;
    END;

    -- The project of the image, without a lock (it never changes): the project row is locked first.
    DECLARE @TargetId int;
    SELECT @TargetId = ProjectId FROM dbo.Images WHERE ImageId = @TargetImageId;

    IF @TargetId IS NULL
    BEGIN
        SELECT CAST(4 AS tinyint) AS Status, CAST(NULL AS uniqueidentifier) AS MaskKey;
        RETURN;
    END;

    DECLARE @Status tinyint, @StillAdmin bit = 0, @Archived bit, @CurrentLabel varchar(6);
    DECLARE @Removed TABLE (MaskKey uniqueidentifier NOT NULL);

    BEGIN TRY
        BEGIN TRANSACTION;

        SELECT @Archived = IsArchived
        FROM dbo.Projects WITH (UPDLOCK, HOLDLOCK)
        WHERE ProjectId = @TargetId;

        SELECT @CurrentLabel = Label
        FROM dbo.Images WITH (UPDLOCK, HOLDLOCK)
        WHERE ImageId = @TargetImageId AND ProjectId = @TargetId;

        SELECT @StillAdmin = 1
        FROM internal.tvf_ValidSession(@TokenHash, @Now)
        WHERE UserId = @ActorId AND Role = 'Admin';

        IF @StillAdmin = 0
            SET @Status = 1;
        ELSE IF @CurrentLabel IS NULL
            SET @Status = 4;   -- deleted in the meantime
        ELSE IF @Archived = 1
            SET @Status = 6;
        ELSE IF @CurrentLabel = @NewLabel
            SET @Status = 0;   -- already so: nothing is written
        ELSE
        BEGIN
            -- An OK image has no defect mask: its annotation goes, and the caller deletes the file.
            IF @NewLabel = 'ok'
                DELETE FROM dbo.Annotations
                OUTPUT deleted.MaskKey INTO @Removed (MaskKey)
                WHERE ImageId = @TargetImageId;

            -- Only the label: Split is never changed by any procedure.
            UPDATE dbo.Images SET Label = @NewLabel WHERE ImageId = @TargetImageId;
            SET @Status = 0;
        END;

        COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH;

    SELECT @Status AS Status, (SELECT TOP (1) MaskKey FROM @Removed) AS MaskKey;
END;
GO

CREATE PROCEDURE app.usp_Images_Delete
    @SessionToken binary(32),
    @ImageId      bigint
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
    DECLARE @TargetImageId bigint = @ImageId;

    DECLARE @Now datetime2(3) = SYSUTCDATETIME();

    DECLARE @ActorId int, @ActorKey varchar(50);
    EXEC internal.usp_Session_RequireAdmin @TokenHash, @Now, @ActorId OUTPUT, @ActorKey OUTPUT;

    IF @ActorId IS NULL
    BEGIN
        SELECT CAST(1 AS tinyint) AS Status, CAST(NULL AS uniqueidentifier) AS StorageKey, CAST(NULL AS uniqueidentifier) AS FileKey,
               CAST(NULL AS varchar(4)) AS Format, CAST(NULL AS uniqueidentifier) AS MaskKey;
        RETURN;
    END;

    IF @TargetImageId IS NULL
    BEGIN
        SELECT CAST(2 AS tinyint) AS Status, CAST(NULL AS uniqueidentifier) AS StorageKey, CAST(NULL AS uniqueidentifier) AS FileKey,
               CAST(NULL AS varchar(4)) AS Format, CAST(NULL AS uniqueidentifier) AS MaskKey;
        RETURN;
    END;

    -- The project of the image, without a lock (it never changes): the project row is locked first.
    DECLARE @TargetId int;
    SELECT @TargetId = ProjectId FROM dbo.Images WHERE ImageId = @TargetImageId;

    IF @TargetId IS NULL
    BEGIN
        SELECT CAST(4 AS tinyint) AS Status, CAST(NULL AS uniqueidentifier) AS StorageKey, CAST(NULL AS uniqueidentifier) AS FileKey,
               CAST(NULL AS varchar(4)) AS Format, CAST(NULL AS uniqueidentifier) AS MaskKey;
        RETURN;
    END;

    DECLARE @Status tinyint, @StillAdmin bit = 0, @Archived bit, @StorageKey uniqueidentifier,
            @Found bit = 0, @FileKey uniqueidentifier = NULL, @Format varchar(4) = NULL, @MaskKey uniqueidentifier = NULL;

    BEGIN TRY
        BEGIN TRANSACTION;

        SELECT @Archived = IsArchived, @StorageKey = StorageKey
        FROM dbo.Projects WITH (UPDLOCK, HOLDLOCK)
        WHERE ProjectId = @TargetId;

        SELECT @Found = 1, @FileKey = FileKey, @Format = Format
        FROM dbo.Images WITH (UPDLOCK, HOLDLOCK)
        WHERE ImageId = @TargetImageId AND ProjectId = @TargetId;

        SELECT @StillAdmin = 1
        FROM internal.tvf_ValidSession(@TokenHash, @Now)
        WHERE UserId = @ActorId AND Role = 'Admin';

        IF @StillAdmin = 0
            SET @Status = 1;
        ELSE IF @Found = 0
            SET @Status = 4;   -- deleted in the meantime
        ELSE IF @Archived = 1
            SET @Status = 6;
        ELSE
        BEGIN
            SELECT @MaskKey = MaskKey FROM dbo.Annotations WITH (UPDLOCK, HOLDLOCK) WHERE ImageId = @TargetImageId;

            DELETE FROM dbo.Annotations WHERE ImageId = @TargetImageId;
            DELETE FROM dbo.Images WHERE ImageId = @TargetImageId;
            SET @Status = 0;
        END;

        COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH;

    -- The files named here are deleted by the caller, now that no row refers to them.
    IF @Status = 0
        SELECT @Status AS Status, @StorageKey AS StorageKey, @FileKey AS FileKey, @Format AS Format, @MaskKey AS MaskKey;
    ELSE
        SELECT @Status AS Status, CAST(NULL AS uniqueidentifier) AS StorageKey, CAST(NULL AS uniqueidentifier) AS FileKey,
               CAST(NULL AS varchar(4)) AS Format, CAST(NULL AS uniqueidentifier) AS MaskKey;
END;
GO

/* ------------------------------------------------------------------------------------------
   app: annotations (Admin only)
------------------------------------------------------------------------------------------ */

CREATE PROCEDURE app.usp_Annotations_Save
    @SessionToken binary(32),
    @ImageId      bigint,
    @MaskKey      uniqueidentifier,
    @MaskSha256   binary(32),
    @DefectPixels int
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
    DECLARE @TargetImageId bigint = @ImageId;
    DECLARE @NewMaskKey uniqueidentifier = @MaskKey;
    DECLARE @NewMaskSha256 binary(32) = @MaskSha256;
    DECLARE @NewDefectPixels int = @DefectPixels;

    DECLARE @Now datetime2(3) = SYSUTCDATETIME();

    DECLARE @ActorId int, @ActorKey varchar(50);
    EXEC internal.usp_Session_RequireAdmin @TokenHash, @Now, @ActorId OUTPUT, @ActorKey OUTPUT;

    IF @ActorId IS NULL
    BEGIN
        SELECT CAST(1 AS tinyint) AS Status, CAST(NULL AS uniqueidentifier) AS MaskKey;
        RETURN;
    END;

    IF @TargetImageId IS NULL
       OR @NewMaskKey IS NULL OR @NewMaskKey = '00000000-0000-0000-0000-000000000000'
       OR @NewMaskSha256 IS NULL
       OR @NewDefectPixels IS NULL OR @NewDefectPixels NOT BETWEEN 1 AND 262144
    BEGIN
        SELECT CAST(2 AS tinyint) AS Status, CAST(NULL AS uniqueidentifier) AS MaskKey;
        RETURN;
    END;

    -- The project of the image, without a lock (it never changes): the project row is locked first.
    DECLARE @TargetId int;
    SELECT @TargetId = ProjectId FROM dbo.Images WHERE ImageId = @TargetImageId;

    IF @TargetId IS NULL
    BEGIN
        SELECT CAST(4 AS tinyint) AS Status, CAST(NULL AS uniqueidentifier) AS MaskKey;
        RETURN;
    END;

    DECLARE @Status tinyint, @StillAdmin bit = 0, @Archived bit, @CurrentLabel varchar(6),
            @MaskKeyUsed bit = 0, @Previous uniqueidentifier = NULL, @HasAnnotation bit = 0;

    BEGIN TRY
        BEGIN TRANSACTION;

        SELECT @Archived = IsArchived
        FROM dbo.Projects WITH (UPDLOCK, HOLDLOCK)
        WHERE ProjectId = @TargetId;

        SELECT @CurrentLabel = Label
        FROM dbo.Images WITH (UPDLOCK, HOLDLOCK)
        WHERE ImageId = @TargetImageId AND ProjectId = @TargetId;

        -- MaskKey is unique across all annotations: its key range is locked, after the project.
        SELECT @MaskKeyUsed = 1 FROM dbo.Annotations WITH (UPDLOCK, HOLDLOCK) WHERE MaskKey = @NewMaskKey;

        SELECT @StillAdmin = 1
        FROM internal.tvf_ValidSession(@TokenHash, @Now)
        WHERE UserId = @ActorId AND Role = 'Admin';

        IF @StillAdmin = 0
            SET @Status = 1;
        -- A key already in use (also by this image's own mask): the client always writes a new
        -- mask under a new key, and returning the old key here would make it delete the new file.
        ELSE IF @MaskKeyUsed = 1
            SET @Status = 2;
        ELSE IF @CurrentLabel IS NULL
            SET @Status = 4;   -- deleted in the meantime
        ELSE IF @Archived = 1
            SET @Status = 6;
        ELSE IF @CurrentLabel = 'ok'
            SET @Status = 5;   -- an OK image has no defect to mark
        ELSE
        BEGIN
            SELECT @HasAnnotation = 1, @Previous = MaskKey
            FROM dbo.Annotations WITH (UPDLOCK, HOLDLOCK)
            WHERE ImageId = @TargetImageId;

            IF @HasAnnotation = 1
                UPDATE dbo.Annotations
                SET MaskKey = @NewMaskKey, MaskSha256 = @NewMaskSha256, DefectPixels = @NewDefectPixels,
                    UpdatedByUserId = @ActorId, UpdatedAt = @Now
                WHERE ImageId = @TargetImageId;
            ELSE
                INSERT INTO dbo.Annotations (ImageId, MaskKey, MaskSha256, DefectPixels, UpdatedByUserId, UpdatedAt)
                VALUES (@TargetImageId, @NewMaskKey, @NewMaskSha256, @NewDefectPixels, @ActorId, @Now);

            SET @Status = 0;
        END;

        COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH;

    -- The replaced mask (if any), whose file the caller deletes.
    SELECT @Status AS Status, CASE WHEN @Status = 0 THEN @Previous END AS MaskKey;
END;
GO

CREATE PROCEDURE app.usp_Annotations_Delete
    @SessionToken binary(32),
    @ImageId      bigint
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
    DECLARE @TargetImageId bigint = @ImageId;

    DECLARE @Now datetime2(3) = SYSUTCDATETIME();

    DECLARE @ActorId int, @ActorKey varchar(50);
    EXEC internal.usp_Session_RequireAdmin @TokenHash, @Now, @ActorId OUTPUT, @ActorKey OUTPUT;

    IF @ActorId IS NULL
    BEGIN
        SELECT CAST(1 AS tinyint) AS Status, CAST(NULL AS uniqueidentifier) AS MaskKey;
        RETURN;
    END;

    IF @TargetImageId IS NULL
    BEGIN
        SELECT CAST(2 AS tinyint) AS Status, CAST(NULL AS uniqueidentifier) AS MaskKey;
        RETURN;
    END;

    -- The project of the image, without a lock (it never changes): the project row is locked first.
    DECLARE @TargetId int;
    SELECT @TargetId = ProjectId FROM dbo.Images WHERE ImageId = @TargetImageId;

    IF @TargetId IS NULL
    BEGIN
        SELECT CAST(4 AS tinyint) AS Status, CAST(NULL AS uniqueidentifier) AS MaskKey;
        RETURN;
    END;

    DECLARE @Status tinyint, @StillAdmin bit = 0, @Archived bit, @ImageFound bit = 0;
    DECLARE @Removed TABLE (MaskKey uniqueidentifier NOT NULL);

    BEGIN TRY
        BEGIN TRANSACTION;

        SELECT @Archived = IsArchived
        FROM dbo.Projects WITH (UPDLOCK, HOLDLOCK)
        WHERE ProjectId = @TargetId;

        SELECT @ImageFound = 1
        FROM dbo.Images WITH (UPDLOCK, HOLDLOCK)
        WHERE ImageId = @TargetImageId AND ProjectId = @TargetId;

        SELECT @StillAdmin = 1
        FROM internal.tvf_ValidSession(@TokenHash, @Now)
        WHERE UserId = @ActorId AND Role = 'Admin';

        IF @StillAdmin = 0
            SET @Status = 1;
        ELSE IF @ImageFound = 0
            SET @Status = 4;   -- deleted in the meantime
        ELSE IF @Archived = 1
            SET @Status = 6;
        ELSE
        BEGIN
            -- No annotation: done, nothing to delete (MaskKey NULL).
            DELETE FROM dbo.Annotations
            OUTPUT deleted.MaskKey INTO @Removed (MaskKey)
            WHERE ImageId = @TargetImageId;
            SET @Status = 0;
        END;

        COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH;

    SELECT @Status AS Status, (SELECT TOP (1) MaskKey FROM @Removed) AS MaskKey;
END;
GO

-- No new grants: GRANT EXECUTE ON SCHEMA::app TO licenta_app (001) covers the procedures above.

INSERT INTO dbo.SchemaVersion (Version, Description) VALUES (3, N'Projects, defect types, images and annotations');
GO
