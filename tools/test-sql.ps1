<#
.SYNOPSIS
    SQL Server LocalDB instance for the integration tests on a Windows development machine.

.DESCRIPTION
    The integration tests create a throw-away database and a SQL login with a password. A default
    SQL Server Express accepts only Windows authentication, so the tests cannot use it. LocalDB
    (installed together with SQL Server Express) is the same engine, runs under the current
    Windows account, accepts SQL logins and needs no administrator rights.

    The instance is separate from localhost\SQLEXPRESS: the application database is never touched.

.EXAMPLE
    . .\tools\test-sql.ps1 start     # dot-source: also sets $env:LICENTA_TEST_SQL in this shell
    dotnet test Licenta.Tests/Licenta.Tests.csproj

.EXAMPLE
    .\tools\test-sql.ps1 stop        # stop and delete the instance and its databases
#>
[CmdletBinding()]
param(
    [Parameter(Position = 0)]
    [ValidateSet('start', 'env', 'stop')]
    [string] $Action = 'start'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$instance = 'LicentaTest'
# LocalDB has no TLS support; it is reachable only from this machine (shared memory / local pipe).
$connectionString = "Server=(localdb)\$instance;Integrated Security=True;Encrypt=False;Connect Timeout=30"

$localDb = Get-Command sqllocaldb -ErrorAction SilentlyContinue
if (-not $localDb) {
    Write-Error 'SqlLocalDB.exe was not found. Install the LocalDB feature of SQL Server Express.'
    return
}

switch ($Action) {
    'start' {
        $existing = & $localDb.Source info
        if ($existing -notcontains $instance) {
            & $localDb.Source create $instance | Out-Null
        }
        & $localDb.Source start $instance | Out-Null
        $env:LICENTA_TEST_SQL = $connectionString
        Write-Host "LocalDB instance '$instance' is running. LICENTA_TEST_SQL is set for this process."
    }
    'env' {
        Write-Output "`$env:LICENTA_TEST_SQL = '$connectionString'"
    }
    'stop' {
        & $localDb.Source stop $instance -k | Out-Null
        & $localDb.Source delete $instance | Out-Null
        Write-Host "LocalDB instance '$instance' was deleted."
    }
}
