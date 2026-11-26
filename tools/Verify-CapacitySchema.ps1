<#
.SYNOPSIS
Read-only verification of the capacity/probe/process-forensics schema.
#>
[CmdletBinding()]
param(
    [string]$Server = '192.0.2.6',
    [string]$Database = 'SharePointMonitoring',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\verify-capacity-schema.log'
)
$ErrorActionPreference = 'Stop'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# verify-capacity-schema " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8
Add-Type -AssemblyName System.Data
$cs = "Server=$Server;Database=$Database;Integrated Security=True;TrustServerCertificate=True;Encrypt=False"
$cn = New-Object System.Data.SqlClient.SqlConnection $cs
$cn.Open()
try {
    $cmd = $cn.CreateCommand()
    $cmd.CommandText = @'
SELECT
  OBJECT_ID(N'dbo.capacity_hourly',N'U') AS capacity_hourly,
  OBJECT_ID(N'dbo.load_test_run',N'U') AS load_test_run,
  OBJECT_ID(N'dbo.capacity_change_event',N'U') AS capacity_change_event,
  OBJECT_ID(N'dbo.availability_probe_target',N'U') AS availability_probe_target,
  OBJECT_ID(N'dbo.availability_probe_result',N'U') AS availability_probe_result,
  OBJECT_ID(N'dbo.client_latency_observation',N'U') AS client_latency_observation,
  OBJECT_ID(N'dbo.process_forensics_snapshot',N'U') AS process_forensics_snapshot,
  COL_LENGTH(N'dbo.server_perf_detail_1min',N'top_processes_json') AS top_processes_json,
  COL_LENGTH(N'dbo.sql_perf_1min',N'host_cpu_percent') AS sql_host_cpu,
  COL_LENGTH(N'dbo.sharepoint_health_snapshot',N'search_crawl_status') AS search_crawl_status,
  CASE WHEN OBJECT_ID(N'ingest.usp_ingest_server_perf_advanced_v1',N'P') IS NOT NULL
       THEN (SELECT COUNT(*) FROM sys.parameters WHERE object_id=OBJECT_ID(N'ingest.usp_ingest_server_perf_advanced_v1'))
       ELSE -1 END AS advanced_proc_parameters,
  CASE WHEN OBJECT_ID(N'dbo.alert_rule',N'U') IS NOT NULL
       THEN (SELECT MAX(scope_type) FROM dbo.alert_rule WHERE rule_code=N'SQL_CPU_HIGH')
       ELSE N'' END AS sql_cpu_scope,
  STUFF((SELECT N',' + c.name FROM sys.columns c
         WHERE c.object_id=OBJECT_ID(N'dbo.server_perf_detail_1min')
         ORDER BY c.column_id FOR XML PATH(''),TYPE).value('.','nvarchar(max)'),1,1,N'') AS perf_detail_columns
'@
    $rd = $cmd.ExecuteReader()
    if ($rd.Read()) {
        $row = [ordered]@{}
        for ($i = 0; $i -lt $rd.FieldCount; $i++) {
            $name = $rd.GetName($i)
            $row[$name] = if ($rd.IsDBNull($i)) { $null } else { $rd.GetValue($i) }
        }
        $json = $row | ConvertTo-Json -Depth 4
        W $json
    }
    $rd.Close()
    $cmd.CommandText = @'
SELECT TOP (1)
  collect_time, host_cpu_percent, physical_memory_mb, available_physical_memory_mb,
  LEN(COALESCE(volume_metrics_json,N'')) AS volume_json_length
FROM dbo.sql_perf_1min
WHERE collect_time >= DATEADD(MINUTE,-15,SYSUTCDATETIME())
ORDER BY collect_time DESC;
'@
    $rd = $cmd.ExecuteReader()
    if ($rd.Read()) {
        W ("latest_sql_perf collect_time={0} host_cpu={1} memory_mb={2} available_mb={3} volume_json_len={4}" -f `
            $rd.GetValue(0), $rd.GetValue(1), $rd.GetValue(2), $rd.GetValue(3), $rd.GetValue(4))
    } else { W 'latest_sql_perf: no row in 15 minutes' }
    $rd.Close()
} finally { $cn.Close(); $cn.Dispose() }
W 'verify-capacity-schema-done'
