/*
    Clears the login throttle (failed-attempt counter, pause and pause level) for one username.

    For a database administrator, to be run manually in SSMS while connected to the Licenta
    database (for example LicentaDb) with an account that is db_owner or sysadmin. The
    application role licenta_app cannot run this: it has no rights on the tables.

    Set the username below and execute. The name is normalized exactly like the application
    does it (trimmed, upper case), so the case you type does not matter. The throttle exists
    for unknown usernames too, so this works whether or not the account exists.

    The throttle table does not store names: its key is
    SHA2_256(EnumerationSecret + UsernameKey), computed here the same way as in
    app.usp_Auth_Begin (db/migrations/001_auth.sql).
*/
SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @Username nvarchar(100) = N'type-the-username-here';

DECLARE @Normalized nvarchar(50) = internal.ufn_NormalizeUsername(@Username);
IF @Normalized IS NULL
    THROW 50000, N'This is not a valid username (3-50 characters: A-Z a-z 0-9 . _ -).', 1;

DECLARE @Key varchar(50) = internal.ufn_UsernameKey(@Normalized);
DECLARE @Secret binary(32) = (SELECT EnumerationSecret FROM dbo.AuthSettings WHERE SettingsId = 1);
DECLARE @ThrottleKey binary(32) = CAST(HASHBYTES('SHA2_256', @Secret + CAST(@Key AS varbinary(50))) AS binary(32));

DELETE FROM dbo.LoginThrottle WHERE ThrottleKey = @ThrottleKey;

IF @@ROWCOUNT = 1
    PRINT N'Throttle cleared for ' + @Key + N'.';
ELSE
    PRINT N'Nothing to clear: ' + @Key + N' had no throttle entry.';
