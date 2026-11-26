[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$DatabaseName,
    [string]$SqlServer = '192.0.2.6',
    [string]$DatabaseOwnerAccount = 'CONTOSO\svc-monitoring',
    [string]$LogPath = 'C:\ProgramData\SharePointMonitoringFreshProof\fresh-database-grant.log',
    [switch]$ConfirmGrant
)

$ErrorActionPreference = 'Stop'
if (-not $ConfirmGrant) { throw 'Pass -ConfirmGrant' }
if ($DatabaseName -notmatch '^[A-Za-z][A-Za-z0-9_]{0,62}$') {
    throw 'DatabaseName must be a simple SQL identifier'
}
New-Item -ItemType Directory -Path (Split-Path -Parent $LogPath) -Force | Out-Null
function Log([string]$Message) {
    $line = '{0} {1}' -f ([DateTime]::UtcNow.ToString('o')), $Message
    $line | Add-Content -LiteralPath $LogPath -Encoding UTF8
    Write-Host $line
}
Set-Content -LiteralPath $LogPath -Value ("# fresh database grant start utc=$([DateTime]::UtcNow.ToString('o'))") -Encoding UTF8

$safeDb = '[' + $DatabaseName.Replace(']', ']]') + ']'
$safeLogin = '[' + $DatabaseOwnerAccount.Replace(']', ']]') + ']'
$escapedLogin = $DatabaseOwnerAccount.Replace("'", "''")
$lastError = $null
for ($attempt = 1; $attempt -le 20; $attempt++) {
    $connection = New-Object System.Data.SqlClient.SqlConnection
    $connection.ConnectionString = "Server=$SqlServer;Database=$DatabaseName;Integrated Security=True;Encrypt=True;TrustServerCertificate=True;Connect Timeout=15"
    try {
        $connection.Open()
        $command = $connection.CreateCommand()
        $command.CommandTimeout = 30
        $command.CommandText = @"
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
        $null = $command.ExecuteNonQuery()
        $command.Dispose()
        Log "granted-database-owner=$DatabaseOwnerAccount database=$DatabaseName attempt=$attempt"
        $inspect = $connection.CreateCommand()
        $inspect.CommandText = @"
SELECT DB_NAME(),SUSER_SNAME(),USER_NAME(),
       (SELECT COUNT(*) FROM sys.tables)
"@
        $reader = $inspect.ExecuteReader()
        try {
            $reader.Read() | Out-Null
            Log ("database-check name={0} login={1} user={2} tables={3}" -f
                $reader.GetString(0), $reader.GetString(1), $reader.GetString(2),
                $reader.GetInt32(3))
        } finally {
            $reader.Dispose()
            $inspect.Dispose()
        }
        Log 'fresh-database-grant-done'
        $connection.Dispose()
        exit 0
    } catch {
        $lastError = $_.Exception.Message
        Log "grant-attempt=$attempt failed=$lastError"
    } finally {
        if ($connection) { $connection.Dispose() }
    }
    Start-Sleep -Seconds 2
}
throw "Unable to grant database access after retries: $lastError"
