param(
    [string]$Server = '192.0.2.6',
    [string]$Database = 'master',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\sql-counters.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ('# sql counters ' + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8
Add-Type -AssemblyName System.Data
$cn = New-Object System.Data.SqlClient.SqlConnection ("Server=$Server;Database=$Database;Integrated Security=True;TrustServerCertificate=True;Encrypt=False")
$cn.Open()
$cmd = $cn.CreateCommand()
$cmd.CommandText = @"
SELECT object_name, counter_name, instance_name, cntr_value, cntr_type
FROM sys.dm_os_performance_counters
WHERE counter_name IN (
 N'CPU usage %', N'Batch Requests/sec', N'Transactions/sec',
 N'Buffer cache hit ratio', N'Buffer cache hit ratio base',
 N'Page life expectancy', N'User Connections',
 N'SQL Compilations/sec', N'SQL Re-Compilations/sec',
 N'Lock Waits/sec', N'Latch Waits/sec')
ORDER BY object_name, counter_name, instance_name;
"@
$rd = $cmd.ExecuteReader()
while ($rd.Read()) { W (($rd.GetValue(0),$rd.GetValue(1),$rd.GetValue(2),$rd.GetValue(3),$rd.GetValue(4)) -join ' | ') }
$rd.Close(); $cmd.Dispose(); $cn.Close(); $cn.Dispose()
W 'sql-counters-done'
