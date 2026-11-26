[CmdletBinding()]
param(
    [string]$Server = '192.0.2.6',
    [string]$Database = 'SharePointMonitoring',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\diag-sql-advanced-grants.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ('# diag advanced grants ' + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8
Add-Type -AssemblyName System.Data
$cs = "Server=$Server;Database=$Database;Integrated Security=True;TrustServerCertificate=True;Encrypt=False"
$cn = New-Object System.Data.SqlClient.SqlConnection $cs
$cn.Open()
try {
    $cmd = $cn.CreateCommand()
    $cmd.CommandText = @"
SELECT p.name AS principal_name, p.type_desc,
       d.class_desc, d.permission_name, d.state_desc,
       CASE WHEN d.class = 3 THEN SCHEMA_NAME(d.major_id) ELSE OBJECT_NAME(d.major_id) END AS object_name
FROM sys.database_permissions d
JOIN sys.database_principals p ON p.principal_id = d.grantee_principal_id
WHERE p.name LIKE N'spm_agent%' OR p.name = N'monitoring_agent_ingest'
ORDER BY p.name, d.class_desc, object_name;
"@
    $rd = $cmd.ExecuteReader()
    do {
        $cols = @(); for ($i=0; $i -lt $rd.FieldCount; $i++) { $cols += $rd.GetName($i) }
        if ($cols.Count -gt 0) { W ('列: ' + ($cols -join ' | ')) }
        while ($rd.Read()) {
            $vals = @(); for ($i=0; $i -lt $rd.FieldCount; $i++) { $vals += $(if ($rd.IsDBNull($i)) { 'NULL' } else { [string]$rd.GetValue($i) }) }
            W ('  ' + ($vals -join ' | '))
        }
    } while ($rd.NextResult())
    $rd.Close()
} finally {
    $cn.Close(); $cn.Dispose()
}
W 'diag-sql-advanced-grants-done'
