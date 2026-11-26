<#
.SYNOPSIS
只读诊断：SQL Collector 的"日志使用率"（sql_database_log → SQL_LOG_USAGE 规则）为什么一行数据都没有。

.DESCRIPTION
采集侧代码在（SqlCollectorService「数据库容量与日志使用率」块 → SqlQueries.LogUsage →
`sys.dm_db_log_space_usage`），入库存储过程也认识 `sql_database_log`（sql\44 已部署），
但 `sql_database_log_1min` 一行都没有。本脚本在**农场机器**上按采集器同样的连接方式
（Database=master + Integrated Security）验证：
  1) 采集服务以什么账号运行；
  2) 该账号在 master 上执行 sys.dm_db_log_space_usage 是否返回行、是否报权限错；
  3) 换成"逐个用户库"执行是否才有数据（DMV 是"当前库"语义，这一点最容易被写错）。

.EXAMPLE
.\tools\Run-OnSharePoint.ps1 -ScriptPath .\tools\Diag-SqlLogUsageSource.ps1 `
  -RemoteHost WIN-0HCOS5TO4J1 -LogFile C:\SharePointMonitoring\tools\diag-sql-logsource.log -LogDoneMarker diag-sql-logsource-done
#>
[CmdletBinding()]
param(
    [string]$Server = '192.0.2.6',
    [string]$Password = $env:ARCHIVE_REMOTE_PASSWORD,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\diag-sql-logsource.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# diag-sql-logsource " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8
Add-Type -AssemblyName System.Data

function Q([string]$database, [string]$sql, [string]$tag) {
    W ("== $tag（Database=$database）==")
    try {
        $cn = New-Object System.Data.SqlClient.SqlConnection ("Server=$Server;Database=$database;Integrated Security=True;TrustServerCertificate=True;Encrypt=False")
        $cn.Open()
        $cmd = $cn.CreateCommand(); $cmd.CommandText = $sql; $cmd.CommandTimeout = 60
        $rd = $cmd.ExecuteReader()
        $cols = @(); for ($i = 0; $i -lt $rd.FieldCount; $i++) { $cols += $rd.GetName($i) }
        W ('  列: ' + ($cols -join ' | '))
        $n = 0
        while ($rd.Read()) {
            $vals = @(); for ($i = 0; $i -lt $rd.FieldCount; $i++) { $vals += $(if ($rd.IsDBNull($i)) { 'NULL' } else { [string]$rd.GetValue($i) }) }
            W ('  ' + ($vals -join ' | ')); $n++
        }
        W ("  行数 = $n")
        $rd.Close(); $cn.Close()
    } catch { W ('  !!! 错误: ' + $_.Exception.Message) }
}

W '== 采集服务账号 =='
try {
    $svc = Get-CimInstance Win32_Service -Filter "Name='SharePointMonitoring.SqlCollector'"
    if ($svc) { W ('  SharePointMonitoring.SqlCollector  StartName=' + $svc.StartName + '  State=' + $svc.State) } else { W '  未找到该服务（本机可能不是采集机）' }
} catch { W ('  查询服务失败: ' + $_.Exception.Message) }

Q 'master' "SELECT SUSER_SNAME() AS login_name, IS_SRVROLEMEMBER('sysadmin') AS is_sysadmin, HAS_PERMS_BY_NAME(NULL,NULL,'VIEW SERVER STATE') AS can_view_server_state" '当前登录权限'
Q 'master' "SELECT DB_NAME(database_id) AS db, total_log_size_in_bytes, used_log_space_in_bytes, used_log_space_in_percent FROM sys.dm_db_log_space_usage" 'master 上下文直接查（采集器就是这么查的）'

# DMV 是"当前库"语义：换到用户库再查一次，看是否有数据
$dbs = @()
try {
    $cn = New-Object System.Data.SqlClient.SqlConnection ("Server=$Server;Database=master;Integrated Security=True;TrustServerCertificate=True;Encrypt=False")
    $cn.Open(); $cmd = $cn.CreateCommand()
    $cmd.CommandText = "SELECT name FROM sys.databases WHERE database_id > 4 AND state_desc = 'ONLINE'"
    $rd = $cmd.ExecuteReader(); while ($rd.Read()) { $dbs += [string]$rd.GetValue(0) }
    $rd.Close(); $cn.Close()
} catch { W ('  枚举数据库失败: ' + $_.Exception.Message) }
W ('  ONLINE 用户库: ' + ($dbs -join ', '))
foreach ($d in $dbs) {
    Q $d "SELECT DB_NAME(database_id) AS db, used_log_space_in_percent FROM sys.dm_db_log_space_usage" ("库 " + $d)
}
W 'diag-sql-logsource-done'
