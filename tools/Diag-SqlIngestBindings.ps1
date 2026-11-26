<#
.SYNOPSIS
Diag: SQL ingest bindings - which login maps to which server_node, and whether the current
login can create the login needed for an additional agent server.

.DESCRIPTION
Read-only. Writes C:\SharePointMonitoring\tools\diag-sql-ingest.log.
#>
[CmdletBinding()]
param(
    [string]$ConnectionString = 'Server=192.0.2.6;Database=SharePointMonitoring;User Id=archive_center;Password=REPLACE_WITH_SECRET;TrustServerCertificate=True;Encrypt=False',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\diag-sql-ingest.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    Write-Host $m
    try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { }
}
Set-Content -LiteralPath $LogPath -Value ("# sql ingest diag " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8
Add-Type -AssemblyName System.Data
$cn = New-Object System.Data.SqlClient.SqlConnection $ConnectionString
$cn.Open()

function Show([string]$title, [string]$sql) {
    W ("== " + $title + " ==")
    $c = $cn.CreateCommand(); $c.CommandText = $sql; $c.CommandTimeout = 60
    try {
        $rd = $c.ExecuteReader()
        $cols = @()
        for ($i = 0; $i -lt $rd.FieldCount; $i++) { $cols += $rd.GetName($i) }
        W ("   " + ($cols -join ' | '))
        while ($rd.Read()) {
            $vals = @()
            for ($i = 0; $i -lt $rd.FieldCount; $i++) { $vals += $(if ($rd.IsDBNull($i)) { 'NULL' } else { [string]$rd.GetValue($i) }) }
            W ("   " + ($vals -join ' | '))
        }
        $rd.Close()
    } catch { W ("   查询失败: " + $_.Exception.Message) }
}

Show "当前登录角色" "SELECT SUSER_SNAME() AS login_name, IS_SRVROLEMEMBER('sysadmin') AS is_sysadmin, IS_SRVROLEMEMBER('securityadmin') AS is_securityadmin, IS_SRVROLEMEMBER('db_owner') AS is_dbowner"
Show "agent_sql_principal 绑定" "SELECT id, principal_name, agent_id, server_node_id, enabled FROM agent_sql_principal ORDER BY id"
Show "SQL 登录（spm/agent/archive 相关）" "SELECT name, type_desc, is_disabled FROM sys.server_principals WHERE type = 'S' AND (name LIKE '%spm%' OR name LIKE '%agent%' OR name LIKE '%archive%') ORDER BY name"
Show "server_node 现状" "SELECT id, environment_id, server_name, agent_id, server_role, status, last_heartbeat FROM server_node ORDER BY id"
Show "直写存储过程权限（谁能执行）" "SELECT prin.name AS principal FROM sys.database_permissions p JOIN sys.database_principals prin ON prin.principal_id = p.grantee_principal_id WHERE p.major_id = OBJECT_ID('ingest.usp_ingest_monitoring_batch_v1') AND p.permission_name = 'EXECUTE'"
$cn.Close()
W 'diag-sql-ingest-done'
