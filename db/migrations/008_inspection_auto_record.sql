/*
    Migration 008 - the automatic recording interval of a camera inspection, kept on the project.
    Contract: docs/inspectie.md, section "Baza de date" (the part about migration 008). Target:
    SQL Server 2019+ (Express). Requires migration 007.

    Runs in the current database. Batches are separated by GO on its own line; the runner
    (db/setup.ps1, test fixtures) executes all batches on one connection inside one
    transaction, so this file contains no BEGIN TRAN / COMMIT of its own. It applies on top of a
    database at version 7 that already holds data: every existing project gets the interval 0
    (a camera run records only when the user asks), which is what the application did before.

    What changes:
    - dbo.Projects.AutoRecordSeconds (int, NOT NULL, default 0, between 0 and 3600): the seconds
      between two results a camera run records in the history by itself; 0 means never.
    - app.usp_Inspection_Projects_List also returns it (the procedure is re-stated in full).
    - app.usp_Inspection_AutoRecord_Set (new) writes it.

    Security model: unchanged from 007. The new procedure, like the other inspection procedures,
    accepts a valid session of ANY active user, Admin or Operator: the interval is a setting of
    the inspection, chosen by whoever inspects, not a property of the dataset. It is the only
    column of dbo.Projects an Operator can change, and only through this procedure, which checks
    the session (internal.usp_Session_RequireUser) and the range itself; the role is never taken
    from the client. The session token is hashed into a local in the first statement and appears
    in no query and in no function call.

    Locks: the new procedure runs one autocommit statement on one row of one table, by its
    primary key, so it never holds a lock while it waits for another. The column is in no index.
    UpdatedAt is left alone: it tells when the project or its dataset settings changed.
*/

IF OBJECT_ID(N'dbo.SchemaVersion', N'U') IS NULL
    THROW 50000, N'Migration 008 requires migration 007, which has not been applied to this database.', 1;
IF NOT EXISTS (SELECT 1 FROM dbo.SchemaVersion WHERE Version = 7)
    THROW 50000, N'Migration 008 requires migration 007, which has not been applied to this database.', 1;
IF EXISTS (SELECT 1 FROM dbo.SchemaVersion WHERE Version >= 8)
    THROW 50000, N'Migration 008 has already been applied to this database.', 1;
GO

/* ------------------------------------------------------------------------------------------
   dbo.Projects: the interval
------------------------------------------------------------------------------------------ */

ALTER TABLE dbo.Projects ADD
    AutoRecordSeconds int NOT NULL
        CONSTRAINT DF_Projects_AutoRecordSeconds DEFAULT (0)
        CONSTRAINT CK_Projects_AutoRecordSeconds CHECK (AutoRecordSeconds BETWEEN 0 AND 3600);
GO

/* ------------------------------------------------------------------------------------------
   app: inspection (any role)
------------------------------------------------------------------------------------------ */

-- The projects an inspection can be run on, by name: 0 and the rows, 1 no valid session,
-- 2 @IncludeArchived is NULL. ChampionVersion / ChampionCreatedAt are NULL without a Champion.
-- The text of 007 with one more column, AutoRecordSeconds, in both statements.
ALTER PROCEDURE app.usp_Inspection_Projects_List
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
        RoiHeight  int              NULL,
        AutoRecordSeconds int       NOT NULL);

    INSERT INTO @Projects (ProjectId, StorageKey, Name, IsArchived, RoiX, RoiY, RoiWidth, RoiHeight, AutoRecordSeconds)
    SELECT p.ProjectId, p.StorageKey, p.Name, p.IsArchived, p.RoiX, p.RoiY, p.RoiWidth, p.RoiHeight, p.AutoRecordSeconds
    FROM dbo.Projects AS p
    WHERE @All = 1 OR p.IsArchived = 0;

    SELECT CAST(0 AS tinyint) AS Status;

    SELECT p.ProjectId, p.StorageKey, p.Name, p.IsArchived, p.RoiX, p.RoiY, p.RoiWidth, p.RoiHeight,
           p.AutoRecordSeconds, m.Version AS ChampionVersion, m.CreatedAt AS ChampionCreatedAt
    FROM @Projects AS p
    LEFT JOIN dbo.Models AS m ON m.ProjectId = p.ProjectId AND m.State = 'champion'
    ORDER BY p.Name, p.ProjectId;
END;
GO

-- Sets the automatic recording interval of a project: 0 done, 1 no valid session, 2 @ProjectId
-- or @Seconds is NULL or @Seconds is outside 0..3600, 3 the project does not exist or is archived.
CREATE PROCEDURE app.usp_Inspection_AutoRecord_Set
    @SessionToken binary(32),
    @ProjectId    int,
    @Seconds      int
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
    DECLARE @Value int = @Seconds;

    DECLARE @Now datetime2(3) = SYSUTCDATETIME();

    DECLARE @ActorId int;
    EXEC internal.usp_Session_RequireUser @TokenHash, @Now, @ActorId OUTPUT;

    IF @ActorId IS NULL
    BEGIN
        SELECT CAST(1 AS tinyint) AS Status;
        RETURN;
    END;

    IF @TargetId IS NULL OR @Value IS NULL OR @Value < 0 OR @Value > 3600
    BEGIN
        SELECT CAST(2 AS tinyint) AS Status;
        RETURN;
    END;

    -- One statement on one row (header). An archived project is not inspected, so it is refused
    -- like a missing one; writing the value it already has is done, not an error.
    DECLARE @Changed int;

    UPDATE dbo.Projects
    SET AutoRecordSeconds = @Value
    WHERE ProjectId = @TargetId AND IsArchived = 0;

    SET @Changed = @@ROWCOUNT;

    SELECT CAST(CASE WHEN @Changed = 1 THEN 0 ELSE 3 END AS tinyint) AS Status;
END;
GO

-- No new grants: GRANT EXECUTE ON SCHEMA::app TO licenta_app (001) covers the new procedure;
-- dbo.Projects is reached only through ownership chaining.

INSERT INTO dbo.SchemaVersion (Version, Description) VALUES (8, N'Inspections: automatic recording interval kept on the project');
GO
