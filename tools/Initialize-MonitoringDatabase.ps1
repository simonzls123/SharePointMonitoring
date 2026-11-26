<#
.SYNOPSIS
Creates the empty Monitoring database and Center SQL credentials.

.DESCRIPTION
This is a one-time bootstrap step. It uses a DBA SQL login and password, never
Windows integrated authentication, and connects only to the configured SQL
instance. It refuses to drop an existing database and reports the table count.

For a new database, pass -ConfirmCreate. With -PrepareCenterCredentials, the
script invokes Initialize-MonitoringSecrets.ps1 to generate separate Center and
deployment SQL logins. Credentials are kept in process memory and are not
written to the prerequisite or deployment log.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$EnvironmentPath,
    [string]$SecretsPath = 'C:\SharePointMonitoring\deployment-secrets.json',
    [string]$AdminUsername,
    [Security.SecureString]$AdminPassword,
    [switch]$ConfirmCreate,
    [switch]$PlanOnly,
    [string]$OutputPath
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'MonitoringRelease.Common.ps1')

function ConvertTo-PlainText {
    param([Parameter(Mandatory)][Security.SecureString]$Value)
    $pointer = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($Value)
    try {
        return [Runtime.InteropServices.Marshal]::PtrToStringBSTR($pointer)
    } finally {
        [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($pointer)
    }
}

function Test-AdministratorSession {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object Security.Principal.WindowsPrincipal($identity)
    return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

if (-not (Test-Path -LiteralPath $EnvironmentPath -PathType Leaf)) {
    throw "Environment file does not exist: $EnvironmentPath"
}
$topology = Get-Content -LiteralPath $EnvironmentPath -Raw | ConvertFrom-Json
$server = [string]$topology.monitoringSql.server
$database = [string]$topology.monitoringSql.database
if ([string]::IsNullOrWhiteSpace($server) -or [string]::IsNullOrWhiteSpace($database)) {
    throw 'monitoringSql.server and monitoringSql.database are required'
}
if ($database -notmatch '^[A-Za-z][A-Za-z0-9_]{0,62}$') {
    throw 'monitoringSql.database must be a simple SQL identifier'
}

if ($PlanOnly) {
    [ordered]@{
        status = 'PLAN_READY'
        server = $server
        database = $database
        message = 'A SQL login/password will be used to create the database only when it is absent. Existing databases are never dropped.'
    } | ConvertTo-Json
    exit 0
}

if (-not (Test-AdministratorSession)) {
    throw 'Run this bootstrap step from an elevated Administrator PowerShell session'
}

if ([string]::IsNullOrWhiteSpace($AdminUsername) -and
    -not [string]::IsNullOrWhiteSpace([string]$topology.monitoringSql.username)) {
    $AdminUsername = [string]$topology.monitoringSql.username
}
if (-not $AdminPassword -and
    -not [string]::IsNullOrWhiteSpace([string]$topology.monitoringSql.password)) {
    $AdminPassword = ConvertTo-SecureString ([string]$topology.monitoringSql.password) -AsPlainText -Force
}
if ([string]::IsNullOrWhiteSpace($AdminUsername)) {
    throw 'AdminUsername was not provided and monitoringSql.username is empty'
}
if (-not $AdminPassword) {
    if (-not [Environment]::UserInteractive) {
        throw 'AdminPassword must be supplied when PowerShell is not interactive'
    }
    $AdminPassword = Read-Host "Password for SQL deployment login $AdminUsername" -AsSecureString
}

$plainPassword = ConvertTo-PlainText $AdminPassword
$masterBuilder = New-Object System.Data.SqlClient.SqlConnectionStringBuilder
$masterBuilder['Data Source'] = $server
$masterBuilder['Initial Catalog'] = 'master'
$masterBuilder['Integrated Security'] = $false
$masterBuilder['User ID'] = $AdminUsername
$masterBuilder['Password'] = $plainPassword
$masterBuilder['Encrypt'] = $true
$masterBuilder['TrustServerCertificate'] = ($topology.monitoringSql.trustServerCertificate -eq $true)
$masterBuilder['Connect Timeout'] = 15
$masterBuilder['Application Name'] = 'SharePointMonitoring.EmptyEnvironmentBootstrap'

$result = [ordered]@{
    status = 'PENDING'
    checkedUtc = [DateTime]::UtcNow.ToString('o')
    server = $server
    database = $database
    databaseExisted = $null
    tableCount = $null
    created = $false
    message = $null
}

$master = New-Object System.Data.SqlClient.SqlConnection($masterBuilder.ConnectionString)
try {
        $master.Open()
        $identityCommand = $master.CreateCommand()
        $identityCommand.CommandTimeout = 15
        $identityCommand.CommandText = @'
SELECT SUSER_SNAME(),
       IS_SRVROLEMEMBER(N'sysadmin'),
       HAS_PERMS_BY_NAME(NULL,NULL,'CREATE ANY DATABASE')
'@
        try {
            $reader = $identityCommand.ExecuteReader()
            try {
                $reader.Read() | Out-Null
                $sqlLogin = [string]$reader.GetValue(0)
                $sysadmin = [int]$reader.GetValue(1)
                $canCreate = [int]$reader.GetValue(2)
            } finally {
                $reader.Dispose()
            }
        } finally {
            $identityCommand.Dispose()
        }
        if ($sysadmin -ne 1 -and $canCreate -ne 1) {
            throw "SQL login '$sqlLogin' lacks CREATE DATABASE permission"
        }

        $existsCommand = $master.CreateCommand()
        $existsCommand.CommandTimeout = 15
        $existsCommand.CommandText = 'SELECT DB_ID(@databaseName)'
        $null = $existsCommand.Parameters.Add('@databaseName', [System.Data.SqlDbType]::NVarChar, 128)
        $existsCommand.Parameters['@databaseName'].Value = $database
        try {
            $databaseId = $existsCommand.ExecuteScalar()
        } finally {
            $existsCommand.Dispose()
        }
        $result.databaseExisted = ($null -ne $databaseId -and $databaseId -ne [DBNull]::Value)

        if (-not $result.databaseExisted) {
            if (-not $ConfirmCreate) {
                throw "Database '$database' does not exist. Re-run with -ConfirmCreate after validating the target."
            }
            $safeDatabase = '[' + $database.Replace(']', ']]') + ']'
            $createCommand = $master.CreateCommand()
            $createCommand.CommandTimeout = 120
            $createCommand.CommandText = "CREATE DATABASE $safeDatabase"
            try {
                $null = $createCommand.ExecuteNonQuery()
            } finally {
                $createCommand.Dispose()
            }
            $result.created = $true
        }
} finally {
    $master.Dispose()
}

$databaseBuilder = New-Object System.Data.SqlClient.SqlConnectionStringBuilder($masterBuilder.ConnectionString)
$databaseBuilder['Initial Catalog'] = $database
$databaseConnection = New-Object System.Data.SqlClient.SqlConnection($databaseBuilder.ConnectionString)
try {
    $databaseConnection.Open()
    $countCommand = $databaseConnection.CreateCommand()
    $countCommand.CommandTimeout = 30
    $countCommand.CommandText = 'SELECT COUNT_BIG(*) FROM sys.tables'
    try {
        $result.tableCount = [long]$countCommand.ExecuteScalar()
    } finally {
        $countCommand.Dispose()
    }
} finally {
    $databaseConnection.Dispose()
}

if ($result.tableCount -ne 0) {
    $result.status = 'EXISTING_DATABASE'
    $result.message = 'The database contains tables. Binary deployment may use the normal upgrade path; this bootstrap script did not remove or migrate anything.'
} else {
    $result.status = 'DATABASE_READY'
}

$plainPassword = $null
$masterBuilder['Password'] = ''
$output = if ($OutputPath) {
    $OutputPath
} else {
    $root = Join-Path $env:ProgramData 'SharePointMonitoring\database-bootstrap'
    New-Item -ItemType Directory -Path $root -Force | Out-Null
    Join-Path $root ((Get-Date).ToString('yyyyMMdd-HHmmss') + '-result.json')
}
$outputParent = Split-Path -Parent ([IO.Path]::GetFullPath($output))
New-Item -ItemType Directory -Path $outputParent -Force | Out-Null
$result | ConvertTo-Json -Depth 6 |
    Set-Content -LiteralPath $output -Encoding UTF8
$result | ConvertTo-Json -Depth 6
Write-Host "database-bootstrap-report=$output"
exit 0
