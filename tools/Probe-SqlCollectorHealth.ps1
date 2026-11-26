<#
.SYNOPSIS
Read-only diagnostics for SqlCollector: service, spool metadata, recent errors and fresh SQL rows.
Does not print appsettings or connection strings.
#>
[CmdletBinding()]
param(
    [string]$MonitoringServer = '192.0.2.6',
    [string]$Database = 'SharePointMonitoring',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\probe-sqlcollector-health.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# probe sqlcollector " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8
$svc = Get-CimInstance Win32_Service -Filter "Name='SharePointMonitoring.SqlCollector'" -ErrorAction SilentlyContinue
W ("service state={0} startName={1} pid={2} exit={3}" -f $svc.State,$svc.StartName,$svc.ProcessId,$svc.ExitCode)
$spool = 'C:\ProgramData\SharePointMonitoring\SqlCollector\spool'
$files = @(Get-ChildItem -LiteralPath $spool -File -ErrorAction SilentlyContinue | Sort-Object LastWriteTime)
W ("spool files={0} bytes={1}" -f $files.Count, ($files | Measure-Object Length -Sum).Sum)
$files | Select-Object -First 5 | ForEach-Object { W ("  " + $_.LastWriteTime.ToString('yyyy-MM-dd HH:mm:ss') + " " + $_.Length + " " + $_.Name) }
W "--- recent SqlCollector errors ---"
Get-WinEvent -FilterHashtable @{LogName='Application';StartTime=(Get-Date).AddHours(-2);Level=1,2,3} -MaxEvents 300 -ErrorAction SilentlyContinue |
    Where-Object {$_.ProviderName -eq 'Monitoring.SqlCollector'} | Select-Object -First 6 | ForEach-Object {
        W ("[" + $_.TimeCreated.ToString('HH:mm:ss') + "] id=" + $_.Id + " " + (($_.Message -split "`r?`n")[0]))
        W $_.Message
    }
Add-Type -AssemblyName System.Data
$cn = New-Object System.Data.SqlClient.SqlConnection "Server=$MonitoringServer;Database=$Database;Integrated Security=True;TrustServerCertificate=True;Encrypt=False"
try {
    $cn.Open()
    $cmd=$cn.CreateCommand()
    $cmd.CommandText=@'
SELECT
 (SELECT MAX(collect_time) FROM sql_perf_1min) AS sql_perf_latest,
 (SELECT MAX(collect_time) FROM sql_connection_1min) AS sql_conn_latest,
 (SELECT MAX(collect_time) FROM sql_request_1min) AS sql_req_latest,
 (SELECT MAX(collect_time) FROM sql_file_io_1min) AS sql_io_latest,
 (SELECT COUNT(*) FROM sql_perf_1min WHERE collect_time >= DATEADD(MINUTE,-20,SYSUTCDATETIME())) AS sql_perf_20m,
 (SELECT MAX(host_cpu_percent) FROM sql_perf_1min WHERE collect_time >= DATEADD(MINUTE,-20,SYSUTCDATETIME())) AS host_cpu_20m,
 (SELECT MAX(LEN(COALESCE(volume_metrics_json,N''))) FROM sql_perf_1min WHERE collect_time >= DATEADD(MINUTE,-20,SYSUTCDATETIME())) AS volume_json_len_20m
'@
    $rd=$cmd.ExecuteReader()
    if($rd.Read()){
        W ("sql_perf_latest={0}; conn={1}; req={2}; io={3}; perf_20m={4}; host_cpu={5}; volume_json_len={6}" -f $rd[0],$rd[1],$rd[2],$rd[3],$rd[4],$rd[5],$rd[6])
    }
    $rd.Close()
} catch { W ("SQL probe failed: " + $_.Exception.Message) } finally { $cn.Close(); $cn.Dispose() }
W 'probe-sqlcollector-health-done'
