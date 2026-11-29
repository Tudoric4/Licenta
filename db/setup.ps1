<#
.SYNOPSIS
    Creates the Licenta database (if missing) and applies the pending migrations.

.DESCRIPTION
    Applies every db/migrations/NNN_*.sql whose number is greater than the current maximum in
    dbo.SchemaVersion, in order. Each migration runs in one transaction on one connection; its
    batches are separated by lines containing only GO. On error the migration is rolled back
    and the script exits with a non-zero code.

    Works on Windows PowerShell 5.1 and PowerShell 7 without sqlcmd: it uses the SqlClient
    that ships with the framework (System.Data.SqlClient).

.PARAMETER Server
    SQL Server instance. Default: localhost\SQLEXPRESS. Windows authentication is used.

.PARAMETER Database
    Database name. Default: LicentaDb. Must match ^[A-Za-z][A-Za-z0-9_]{0,62}$.

.PARAMETER Reset
    Drop the database first. ALL DATA IS DELETED. Asks for the database name unless -Force.

.PARAMETER Force
    Skip the typed confirmation of -Reset.

.PARAMETER GrantTo
    Windows account (DOMAIN\user or MACHINE\user; a bare name means this computer) to add as
    a database user and member of the role licenta_app. A login is created if missing.

.PARAMETER ConnectionString
    Full connection string to the server's master database. Overrides -Server and Windows
    authentication (used by automated tests with SQL authentication). Never printed.

.EXAMPLE
    .\db\setup.ps1
.EXAMPLE
    .\db\setup.ps1 -Reset
.EXAMPLE
    .\db\setup.ps1 -GrantTo 'LINE-PC\operator1'
#>
[CmdletBinding()]
param(
    [string] $Server = 'localhost\SQLEXPRESS',
    [string] $Database = 'LicentaDb',
    [switch] $Reset,
    [switch] $Force,
    [string] $GrantTo,
    [string] $ConnectionString
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# --- SqlClient ------------------------------------------------------------------------------
# Windows PowerShell 5.1 (.NET Framework) and PowerShell 7.x both ship System.Data.SqlClient.
# If a future PowerShell drops it, Microsoft.Data.SqlClient is used when it is already loadable
# (for example through the SqlServer module); otherwise the script stops with a clear message.
$script:SqlNamespace = $null
foreach ($candidate in @('System.Data.SqlClient', 'Microsoft.Data.SqlClient')) {
    try { Add-Type -AssemblyName $candidate -ErrorAction Stop } catch { }
    if ($null -ne ("$candidate.SqlConnection" -as [type])) {
        $script:SqlNamespace = $candidate
        break
    }
}
if ($null -eq $script:SqlNamespace) {
    Write-Host -ForegroundColor Red 'ERROR: No SqlClient found (System.Data.SqlClient or Microsoft.Data.SqlClient). Use Windows PowerShell 5.1 or PowerShell 7.'
    exit 2
}

function New-SqlObject([string] $TypeName, [object[]] $Arguments = @()) {
    return New-Object -TypeName "$($script:SqlNamespace).$TypeName" -ArgumentList $Arguments
}

function New-Connection([string] $InitialCatalog) {
    # The builder is an IDictionary: PowerShell maps property syntax to keys, so the explicit
    # constructor and get_ConnectionString() are used instead of the ConnectionString property.
    if ([string]::IsNullOrWhiteSpace($ConnectionString)) {
        $builder = New-SqlObject 'SqlConnectionStringBuilder'
        $builder['Data Source'] = $Server
        $builder['Integrated Security'] = $true
        $builder['Encrypt'] = $true
        # Local SQL Server Express uses a self-signed certificate, so it cannot be validated.
        # The connection is still encrypted; set up a trusted certificate for remote servers.
        $builder['TrustServerCertificate'] = $true
    }
    else {
        $builder = New-SqlObject 'SqlConnectionStringBuilder' @(, $ConnectionString)
    }
    $builder['Initial Catalog'] = $InitialCatalog
    $builder['Application Name'] = 'Licenta setup'
    $connection = New-SqlObject 'SqlConnection' @(, $builder.get_ConnectionString())
    $connection.Open()
    return $connection
}

function Invoke-Sql {
    param(
        [Parameter(Mandatory)] $Connection,
        [Parameter(Mandatory)] [string] $Sql,
        [hashtable] $Parameters = @{},
        $Transaction = $null,
        [switch] $Scalar
    )
    $command = $Connection.CreateCommand()
    try {
        $command.CommandText = $Sql
        $command.CommandTimeout = 600
        if ($null -ne $Transaction) { $command.Transaction = $Transaction }
        foreach ($name in $Parameters.Keys) {
            $p = $command.Parameters.Add("@$name", [System.Data.SqlDbType]::NVarChar, 256)
            $p.Value = $Parameters[$name]
        }
        if ($Scalar) { return $command.ExecuteScalar() }
        [void] $command.ExecuteNonQuery()
    }
    finally {
        $command.Dispose()
    }
}

# The SQL Server message, without PowerShell's MethodInvocationException wrapper.
function Get-ErrorText($ErrorRecord) {
    $e = $ErrorRecord.Exception
    while ($null -ne $e) {
        if ($e.GetType().Name -eq 'SqlException') { return $e.Message }
        if ($null -eq $e.InnerException) { return $e.Message }
        $e = $e.InnerException
    }
    return $ErrorRecord.ToString()
}

function Get-SchemaVersion($Connection) {
    $exists = Invoke-Sql $Connection "SELECT CASE WHEN OBJECT_ID(N'dbo.SchemaVersion', N'U') IS NULL THEN 0 ELSE 1 END" -Scalar
    if ($exists -eq 0) { return 0 }
    return [int] (Invoke-Sql $Connection 'SELECT ISNULL(MAX(Version), 0) FROM dbo.SchemaVersion' -Scalar)
}

# --- Input validation -----------------------------------------------------------------------
# CREATE/DROP DATABASE cannot take the name as a parameter. The name is validated strictly here
# and then quoted again on the server with QUOTENAME.
if ($Database -cnotmatch '^[A-Za-z][A-Za-z0-9_]{0,62}$') {
    Write-Host -ForegroundColor Red 'ERROR: Invalid -Database: use a letter followed by up to 62 letters, digits or underscores.'
    exit 2
}
if ($Database -in @('master', 'model', 'msdb', 'tempdb')) {
    Write-Host -ForegroundColor Red 'ERROR: Invalid -Database: system databases cannot be used.'
    exit 2
}

$grantAccount = $null
if (-not [string]::IsNullOrWhiteSpace($GrantTo)) {
    $grantAccount = $GrantTo.Trim()
    if ($grantAccount -notmatch '\\') { $grantAccount = "$([Environment]::MachineName)\$grantAccount" }
    # DOMAIN\user: NetBIOS-style domain or machine name, then a Windows user name.
    if ($grantAccount -cnotmatch '^[A-Za-z0-9][A-Za-z0-9._-]{0,62}\\[A-Za-z0-9][A-Za-z0-9 ._$-]{0,103}$') {
        Write-Host -ForegroundColor Red 'ERROR: Invalid -GrantTo: expected DOMAIN\user or MACHINE\user.'
        exit 2
    }
}

$migrationsDir = Join-Path $PSScriptRoot 'migrations'
$migrations = @(Get-ChildItem -LiteralPath $migrationsDir -Filter '*.sql' -File |
    ForEach-Object {
        if ($_.Name -match '^(\d{3})_[A-Za-z0-9_-]+\.sql$') {
            [pscustomobject]@{ Number = [int]$Matches[1]; File = $_ }
        }
    } |
    Sort-Object Number)
$duplicates = @($migrations | Group-Object Number | Where-Object Count -gt 1)
if ($duplicates.Count -gt 0) {
    Write-Host -ForegroundColor Red "ERROR: Two migrations share the number $($duplicates[0].Name)."
    exit 2
}

# --- Reset ----------------------------------------------------------------------------------
$master = $null
try {
    $master = New-Connection 'master'

    if ($Reset) {
        $dbExists = Invoke-Sql $master 'SELECT CASE WHEN DB_ID(@db) IS NULL THEN 0 ELSE 1 END' @{ db = $Database } -Scalar
        if ($dbExists -eq 1) {
            if (-not $Force) {
                Write-Host ''
                Write-Host "WARNING: -Reset drops the database '$Database'. ALL DATA IN IT WILL BE DELETED." -ForegroundColor Red
                $typed = Read-Host 'Type the database name to confirm'
                if ($typed -cne $Database) {
                    Write-Host 'Confirmation did not match. Nothing was changed.'
                    exit 1
                }
            }
            Invoke-Sql $master @'
DECLARE @q nvarchar(300) = QUOTENAME(@db);
DECLARE @sql nvarchar(max) =
    N'ALTER DATABASE ' + @q + N' SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE ' + @q + N';';
EXEC sys.sp_executesql @sql;
'@ @{ db = $Database }
            Write-Host "Database '$Database' dropped."
        }
    }

    # --- Create -----------------------------------------------------------------------------
    $dbExists = Invoke-Sql $master 'SELECT CASE WHEN DB_ID(@db) IS NULL THEN 0 ELSE 1 END' @{ db = $Database } -Scalar
    if ($dbExists -eq 0) {
        Invoke-Sql $master @'
DECLARE @sql nvarchar(max) = N'CREATE DATABASE ' + QUOTENAME(@db) + N';';
EXEC sys.sp_executesql @sql;
'@ @{ db = $Database }
        Write-Host "Database '$Database' created."

        # Defence in depth: Query Store persists plans, with sniffed parameter values, in the
        # database file. The procedures never pass secrets to queries, but turn it off anyway.
        # Not supported everywhere (older versions, some editions): warn and continue.
        try {
            Invoke-Sql $master @'
DECLARE @sql nvarchar(max) = N'ALTER DATABASE ' + QUOTENAME(@db) + N' SET QUERY_STORE = OFF;';
EXEC sys.sp_executesql @sql;
'@ @{ db = $Database }
            Write-Host 'Query Store turned off for the database.'
        }
        catch {
            Write-Host "WARNING: could not turn Query Store off: $(Get-ErrorText $_)" -ForegroundColor Yellow
        }
    }
}
catch {
    Write-Host "ERROR: $(Get-ErrorText $_)" -ForegroundColor Red
    exit 1
}
finally {
    if ($null -ne $master) { $master.Dispose() }
}

# --- Migrations -----------------------------------------------------------------------------
$db = $null
try {
    $db = New-Connection $Database
    $current = Get-SchemaVersion $db
    $pending = @($migrations | Where-Object { $_.Number -gt $current })

    if ($pending.Count -eq 0) {
        Write-Host "Schema is up to date (version $current)."
    }

    foreach ($migration in $pending) {
        $name = $migration.File.Name
        Write-Host "Applying $name ..."
        $text = [System.IO.File]::ReadAllText($migration.File.FullName)
        $batches = [regex]::Split($text, '^\s*GO\s*$', [System.Text.RegularExpressions.RegexOptions]::Multiline -bor
                                                        [System.Text.RegularExpressions.RegexOptions]::IgnoreCase)
        $transaction = $db.BeginTransaction()
        $batchNumber = 0
        try {
            foreach ($batch in $batches) {
                $batchNumber++
                if ([string]::IsNullOrWhiteSpace($batch)) { continue }
                Invoke-Sql $db $batch -Transaction $transaction
            }
            # The migration must record its own version; otherwise the runner would apply it again.
            $recorded = [int] (Invoke-Sql $db 'SELECT ISNULL(MAX(Version), 0) FROM dbo.SchemaVersion' -Transaction $transaction -Scalar)
            if ($recorded -ne $migration.Number) {
                $batchNumber = 'final check'
                throw "Migration $name did not record version $($migration.Number) in dbo.SchemaVersion."
            }
            $transaction.Commit()
        }
        catch {
            $message = Get-ErrorText $_
            try { $transaction.Rollback() } catch { }
            Write-Host "ERROR in $name (batch ${batchNumber}): $message" -ForegroundColor Red
            Write-Host "Migration $name was rolled back." -ForegroundColor Red
            exit 1
        }
        finally {
            $transaction.Dispose()
        }
        Write-Host "Applied $name."
    }

    # --- Grant ------------------------------------------------------------------------------
    if ($null -ne $grantAccount) {
        # Names go in as parameters and are quoted with QUOTENAME on the server.
        $loginExists = Invoke-Sql $db 'SELECT CASE WHEN SUSER_ID(@acct) IS NULL THEN 0 ELSE 1 END' @{ acct = $grantAccount } -Scalar
        if ($loginExists -eq 0) {
            Invoke-Sql $db @'
DECLARE @sql nvarchar(max) =
    N'CREATE LOGIN ' + QUOTENAME(@acct) + N' FROM WINDOWS WITH DEFAULT_DATABASE = ' + QUOTENAME(@db) + N';';
EXEC sys.sp_executesql @sql;
'@ @{ acct = $grantAccount; db = $Database }
        }
        Invoke-Sql $db @'
IF DATABASE_PRINCIPAL_ID(@acct) IS NULL
BEGIN
    DECLARE @create nvarchar(max) = N'CREATE USER ' + QUOTENAME(@acct) + N' FOR LOGIN ' + QUOTENAME(@acct) + N';';
    EXEC sys.sp_executesql @create;
END;
IF IS_ROLEMEMBER(N'licenta_app', @acct) = 0
BEGIN
    DECLARE @add nvarchar(max) = N'ALTER ROLE licenta_app ADD MEMBER ' + QUOTENAME(@acct) + N';';
    EXEC sys.sp_executesql @add;
END;
'@ @{ acct = $grantAccount }
        Write-Host "Account '$grantAccount' is a member of licenta_app."
    }

    # --- Summary ----------------------------------------------------------------------------
    $version = Get-SchemaVersion $db
    $hasUsers = $false
    $usersTable = Invoke-Sql $db "SELECT CASE WHEN OBJECT_ID(N'dbo.Users', N'U') IS NULL THEN 0 ELSE 1 END" -Scalar
    if ($usersTable -eq 1) {
        $hasUsers = [int] (Invoke-Sql $db 'SELECT CASE WHEN EXISTS (SELECT 1 FROM dbo.Users) THEN 1 ELSE 0 END' -Scalar) -eq 1
    }
    Write-Host ''
    Write-Host "Database:       $Database"
    Write-Host "Schema version: $version"
    Write-Host "Users exist:    $(if ($hasUsers) { 'yes' } else { 'no' })"
    if (-not $hasUsers) {
        Write-Host 'Next step: start the application to create the first administrator.'
    }
}
catch {
    Write-Host "ERROR: $(Get-ErrorText $_)" -ForegroundColor Red
    exit 1
}
finally {
    if ($null -ne $db) { $db.Dispose() }
}

exit 0
