<#
.SYNOPSIS
Provision a per-server SQL login for Monitoring.Agent direct-SQL ingest (ASCII only; run on the center host
with the scheduled-task transport so it carries domain credentials / sysadmin rights).

.DESCRIPTION
ingest.usp_ingest_monitoring_batch_v1 resolves ORIGINAL_LOGIN() against dbo.agent_sql_principal, whose
principal_name and agent_id are BOTH unique -> one SQL login per server. This script:
  1) creates the login with a generated strong password (if missing)
  2) creates the DB user and grants EXECUTE on the ingest proc + REFERENCES/EXECUTE on all TVP types
  3) inserts the agent_sql_principal binding (login <-> agent_id <-> server_node)
  4) writes the generated password to -SecretFile (read it back over the admin share, then configure the agent)

.EXAMPLE
.\Provision-AgentSqlLogin.ps1 -LoginName spm_agent_16 -AgentId WIN-BTK47LMFDFJ -ServerNodeId 69
#>
[CmdletBinding()]
param(
    [string]$SqlServer = '192.0.2.6',
    [string]$MonitoringDb = 'SharePointMonitoring',
    [Parameter(Mandatory = $true)][string]$LoginName,
    [Parameter(Mandatory = $true)][string]$AgentId,
    [Parameter(Mandatory = $true)][long]$ServerNodeId,
    [int]$PasswordLength = 24,
    [string]$SecretFile = 'C:\SharePointMonitoring\tools\agent-sql.secret',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\provision-agent-sql.log'
)
$ErrorActionPreference = 'Stop'
function W([string]$m) { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 }
trap { W ("!!! ERROR: " + $_.Exception.Message); exit 1 }
Set-Content -LiteralPath $LogPath -Value ("# provision agent sql login " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8

Add-Type -AssemblyName System.Data
function New-StrongPassword([int]$len) {
    $upper = 'ABCDEFGHJKLMNPQRSTUVWXYZ'; $lower = 'abcdefghijkmnopqrstuvwxyz'
    $digit = '23456789'; $symbol = '!#$%*-_=+'
    $all = $upper + $lower + $digit + $symbol
    $rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
    $bytes = New-Object byte[] 64; $rng.GetBytes($bytes)
    $chars = @()
    $chars += $upper[$bytes[0] % $upper.Length]
    $chars += $lower[$bytes[1] % $lower.Length]
    $chars += $digit[$bytes[2] % $digit.Length]
    $chars += $symbol[$bytes[3] % $symbol.Length]
    for ($i = 4; $i -lt $len; $i++) { $chars += $all[$bytes[$i] % $all.Length] }
    # 打散顺序
    for ($i = $chars.Count - 1; $i -gt 0; $i--) {
        $j = $bytes[($i + 32) % 64] % ($i + 1)
        $t = $chars[$i]; $chars[$i] = $chars[$j]; $chars[$j] = $t
    }
    return (-join $chars)
}
function Exec([System.Data.SqlClient.SqlConnection]$cn, [string]$sql, [string]$db) {
    if ($db) { $cn.ChangeDatabase($db) }
    $c = $cn.CreateCommand(); $c.CommandText = $sql; $c.CommandTimeout = 120
    return $c.ExecuteNonQuery()
}
function Scalar([System.Data.SqlClient.SqlConnection]$cn, [string]$sql, [string]$db) {
    if ($db) { $cn.ChangeDatabase($db) }
    $c = $cn.CreateCommand(); $c.CommandText = $sql; $c.CommandTimeout = 120
    return $c.ExecuteScalar()
}

$csMaster = "Server=$SqlServer;Database=master;Integrated Security=True;TrustServerCertificate=True;Encrypt=False"
$cn = New-Object System.Data.SqlClient.SqlConnection $csMaster
$cn.Open()
W ("connected: " + $SqlServer + " as " + (Scalar $cn 'SELECT SUSER_SNAME()') + " sysadmin=" + (Scalar $cn "SELECT IS_SRVROLEMEMBER('sysadmin')"))

$exists = Scalar $cn ("SELECT COUNT(1) FROM sys.server_principals WHERE name = N'" + $LoginName.Replace("'", "''") + "'")
if ($exists -eq 0) {
    $pwd = New-StrongPassword $PasswordLength
    $sql = "CREATE LOGIN [" + $LoginName + "] WITH PASSWORD = N'" + $pwd.Replace("'", "''") + "', CHECK_POLICY = ON, CHECK_EXPIRATION = OFF"
    Exec $cn $sql | Out-Null
    Set-Content -LiteralPath $SecretFile -Value ("login=" + $LoginName + "`npassword=" + $pwd) -Encoding UTF8
    W ("created login " + $LoginName + " (password written to " + $SecretFile + ")")
} else {
    W ("login already exists: " + $LoginName + " (skipped create; secret file NOT written)")
}

$db = $MonitoringDb
$u = "[" + $LoginName + "]"
Exec $cn ("SELECT 1") $db | Out-Null
if ((Scalar $cn ("SELECT COUNT(1) FROM sys.database_principals WHERE name = N'" + $LoginName.Replace("'", "''") + "'") $db) -eq 0) {
    Exec $cn ("CREATE USER " + $u + " FOR LOGIN " + $u) $db | Out-Null
    W ("created database user " + $LoginName)
}
Exec $cn ("GRANT EXECUTE ON OBJECT::[ingest].[usp_ingest_monitoring_batch_v1] TO " + $u) $db | Out-Null
$tvps = @('IisRequestRawV1', 'Request5minSummaryV1', 'IisUserActivityV1', 'UlsLogRawV1', 'EventLogRawV1',
    'ServerPerfV1', 'AppPoolStatusV1', 'ServiceStatusV1', 'SqlDatabaseLogV1')
foreach ($t in $tvps) {
    Exec $cn ("GRANT EXECUTE, REFERENCES ON TYPE::[ingest].[" + $t + "] TO " + $u) $db | Out-Null
}
W ("granted EXECUTE on ingest proc + " + $tvps.Count + " TVP types")

$bind = Scalar $cn ("SELECT COUNT(1) FROM dbo.agent_sql_principal WHERE principal_name = N'" + $LoginName.Replace("'", "''") + "'") $db
if ($bind -eq 0) {
    Exec $cn ("INSERT INTO dbo.agent_sql_principal (principal_name, agent_id, server_node_id, enabled) VALUES (N'" +
        $LoginName + "', N'" + $AgentId + "', " + $ServerNodeId + ", 1)") $db | Out-Null
    W ("bound " + $LoginName + " -> " + $AgentId + " / node " + $ServerNodeId)
} else {
    Exec $cn ("UPDATE dbo.agent_sql_principal SET agent_id = N'" + $AgentId + "', server_node_id = " + $ServerNodeId +
        ", enabled = 1, updated_at = SYSUTCDATETIME() WHERE principal_name = N'" + $LoginName + "'") $db | Out-Null
    W "binding updated"
}

W "== self check =="
$chk = $cn.CreateCommand(); $chk.CommandText = "SELECT principal_name, agent_id, server_node_id, enabled FROM dbo.agent_sql_principal WHERE principal_name = N'" + $LoginName + "'"
$chk.CommandTimeout = 60
$rd = $chk.ExecuteReader()
while ($rd.Read()) { W ("  binding: " + $rd.GetValue(0) + " | " + $rd.GetValue(1) + " | node " + $rd.GetValue(2) + " | enabled " + $rd.GetValue(3)) }
$rd.Close()
$cn.Close()
W "provision-agent-sql-done"
