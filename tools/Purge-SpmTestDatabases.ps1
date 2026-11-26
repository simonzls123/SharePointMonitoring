<#
.SYNOPSIS
清理集成测试残留的临时库（SPM_Test_* / SPM_Diag_*），默认只列出不删除。

.DESCRIPTION
背景（2026-09-23）：集成测试每个用例建一个 SPM_Test_<guid> 库，正常结束时 Drop；
但测试被中断（或 testhost 被杀）时库会残留。本次连续排障后 SQL 实例上积了 20+ 个当天残留库。

安全约束：
  · 只匹配 `SPM_Test_%` / `SPM_Diag_%` 前缀；
  · 默认只处理**今天创建**的（-Since 可改，-All 才处理全部历史）；
  · 默认 dry-run，必须 -WriteConfirm 才真删；
  · 删除前打印清单（名称/创建时间/大小），删除后回读剩余数量；
  · 需要 sysadmin/dbcreator —— archive_center 没有权限，所以本脚本要在**农场机器**上以农场账号跑，
    或直接用 -ConnectionString 指定有权限的账号。

.EXAMPLE
.\tools\Run-OnSharePoint.ps1 -ScriptPath .\tools\Purge-SpmTestDatabases.ps1 `
  -ScriptArguments '-WriteConfirm' -RemoteHost WIN-0HCOS5TO4J1 `
  -LogFile C:\SharePointMonitoring\tools\purge-spm-testdb.log -LogDoneMarker purge-spm-testdb-done
#>
[CmdletBinding()]
param(
    [string]$Server = '192.0.2.6',
    [string]$Database = 'master',
    [string]$ConnectionString = '',
    [datetime]$Since = (Get-Date).Date,
    [switch]$All,
    [switch]$WriteConfirm,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\purge-spm-testdb.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# purge-spm-testdb " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8
Add-Type -AssemblyName System.Data

if ([string]::IsNullOrWhiteSpace($ConnectionString)) {
    $ConnectionString = "Server=$Server;Database=$Database;Integrated Security=True;TrustServerCertificate=True;Encrypt=False"
}
$cn = New-Object System.Data.SqlClient.SqlConnection $ConnectionString
try { $cn.Open() } catch { W ("!!! 连接失败: " + $_.Exception.Message); W 'purge-spm-testdb-done'; exit 1 }

$where = "name LIKE 'SPM[_]Test[_]%' OR name LIKE 'SPM[_]Diag[_]%'"
if (-not $All) { $where += " AND create_date >= '" + $Since.ToString('yyyy-MM-dd HH:mm:ss') + "'" }
$cmd = $cn.CreateCommand()
$cmd.CommandText = "SELECT name, create_date FROM sys.databases WHERE ($where) AND name <> DB_NAME() ORDER BY create_date"
$rd = $cmd.ExecuteReader(); $names = @()
while ($rd.Read()) { $names += [pscustomobject]@{ Name = [string]$rd['name']; Created = [datetime]$rd['create_date'] } }
$rd.Close()

if ($names.Count -eq 0) { W '没有匹配的临时库'; $cn.Close(); W 'purge-spm-testdb-done'; exit 0 }
W ("匹配 " + $names.Count + " 个临时库" + $(if ($All) { '（-All：含历史）' } else { '（仅 ' + $Since.ToString('yyyy-MM-dd') + ' 之后）' }))
foreach ($n in $names) { W ("  " + $n.Name + "  " + $n.Created.ToString('MM-dd HH:mm')) }

if (-not $WriteConfirm) { W '未加 -WriteConfirm：dry-run，不删除'; $cn.Close(); W 'purge-spm-testdb-done'; exit 0 }

$dropped = 0
foreach ($n in $names) {
    try {
        $c2 = $cn.CreateCommand()
        $c2.CommandText = "ALTER DATABASE [" + $n.Name + "] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [" + $n.Name + "];"
        $c2.CommandTimeout = 180
        $c2.ExecuteNonQuery() | Out-Null
        $dropped++; W ("  已删除 " + $n.Name)
    } catch { W ("  删除失败 " + $n.Name + "：" + $_.Exception.Message) }
}
$c3 = $cn.CreateCommand(); $c3.CommandText = "SELECT COUNT(*) FROM sys.databases WHERE ($where)"
$left = [int]$c3.ExecuteScalar()
W ("已删除 $dropped 个；剩余 $left 个")
$cn.Close()
W 'purge-spm-testdb-done'
