<#
.SYNOPSIS
Creates one empty Monitoring database for a clean-install drill.

.DESCRIPTION
Runs under a Windows identity that has SQL Server CREATE DATABASE permission.
It never drops or modifies an existing database. The named Windows account is
granted db_owner temporarily so the Center bootstrap can initialize schema 68.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$DatabaseName,
    [string]$SqlServer = '192.0.2.6',
    [string]$DatabaseOwnerAccount = 'CONTOSO\svc-monitoring',
    [string]$LogPath = 'C:\ProgramData\SharePointMonitoringFreshProof\fresh-database.log',
    [switch]$ConfirmCreate
)

$ErrorActionPreference = 'Stop'
if (-not $ConfirmCreate) { throw 'Pass -ConfirmCreate for the isolated clean-install database' }
if ($DatabaseName -notmatch '^[A-Za-z][A-Za-z0-9_]{0,62}$') {
    throw 'DatabaseName must be a simple SQL identifier'
}
New-Item -ItemType Directory -Path (Split-Path -Parent $LogPath) -Force | Out-Null
function Log([string]$Message) {
    $line = '{0} {1}' -f ([DateTime]::UtcNow.ToString('o')), $Message
    $line | Add-Content -LiteralPath $LogPath -Encoding UTF8
    Write-Host $line
}
Set-Content -LiteralPath $LogPath -Value ("# fresh database start utc=$([DateTime]::UtcNow.ToString('o'))") -Encoding UTF8

$master = New-Object System.Data.SqlClient.SqlConnection
$master.ConnectionString = "Server=$SqlServer;Database=master;Integrated Security=True;Encrypt=True;TrustServerCertificate=True;Connect Timeout=15"
$master.Open()
try {
    $identity = $master.CreateCommand()
    $identity.CommandText = "SELECT SUSER_SNAME(),IS_SRVROLEMEMBER('sysadmin'),HAS_PERMS_BY_NAME(NULL,NULL,'CREATE ANY DATABASE')"
    $reader = $identity.ExecuteReader()
    try {
        $reader.Read() | Out-Null
        $login = $reader.GetString(0)
        $sysadmin = $reader.GetInt32(1)
        $canCreate = $reader.GetInt32(2)
    } finally {
        $reader.Dispose()
        $identity.Dispose()
    }
    Log "sql-login=$login sysadmin=$sysadmin createDatabase=$canCreate"
    if ($canCreate -ne 1) { throw 'Integrated identity cannot create a database on the Monitoring SQL instance' }

    $exists = $master.CreateCommand()
    $exists.CommandText = "SELECT DB_ID(N'$DatabaseName')"
    try { $databaseId = $exists.ExecuteScalar() } finally { $exists.Dispose() }
    if ($null -ne $databaseId -and $databaseId -ne [DBNull]::Value) {
        throw "Database already exists; refusing to overwrite it: $DatabaseName"
    }

    $safeDb = '[' + $DatabaseName.Replace(']', ']]') + ']'
    $safeLogin = '[' + $DatabaseOwnerAccount.Replace(']', ']]') + ']'
    $escapedLogin = $DatabaseOwnerAccount.Replace("'", "''")
    $create = $master.CreateCommand()
    $create.CommandTimeout = 120
    $create.CommandText = @"
IF SUSER_ID(N'$($DatabaseOwnerAccount.Replace("'", "''"))') IS NULL
    CREATE LOGIN $safeLogin FROM WINDOWS;
CREATE DATABASE $safeDb;
"@
    $null = $create.ExecuteNonQuery()
    $create.Dispose()
    Log "created-database=$DatabaseName"

    $database = New-Object System.Data.SqlClient.SqlConnection
    $database.ConnectionString = "Server=$SqlServer;Database=$DatabaseName;Integrated Security=True;Encrypt=True;TrustServerCertificate=True;Connect Timeout=15"
    $database.Open()
    try {
        $grant = $database.CreateCommand()
        $grant.CommandText = @"
DECLARE @sid varbinary(85)=SUSER_SID(N'$escapedLogin');
DECLARE @user sysname=(SELECT name FROM sys.database_principals WHERE sid=@sid AND type IN ('U','S','G'));
IF @user IS NULL
BEGIN
    CREATE USER $safeLogin FOR LOGIN $safeLogin;
    SET @user=N'$escapedLogin';
END
IF @user<>N'dbo'
BEGIN
    DECLARE @sql nvarchar(max)=N'ALTER ROLE db_owner ADD MEMBER '+QUOTENAME(@user);
    EXEC sys.sp_executesql @sql;
END
"@
        $null = $grant.ExecuteNonQuery()
        $grant.Dispose()
    } finally {
        $database.Dispose()
    }
    Log "database-owner=$DatabaseOwnerAccount"
    Log 'fresh-database-done'
} finally {
    $master.Dispose()
}
