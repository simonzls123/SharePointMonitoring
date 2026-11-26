<#
.SYNOPSIS
在 SharePoint 服务器上以**集成认证**（农场管理员 = SQL 实例 sysadmin）执行 sql\ 下的升级脚本。

.DESCRIPTION
中心库的 archive_center 登录只有 DML 权限，DDL 升级（CREATE TYPE / DROP PROCEDURE）
会在那边被拒。SQL 侧的升级必须在服务器上用集成认证跑。

约定：脚本从 C:\SharePointMonitoring\sql\<SqlFile> 读取，按 GO 分批执行，失败即停。
参数只接受**不含空格**的文件名，便于通过 Run-OnSharePoint.ps1 -ScriptArguments 传递。

.EXAMPLE
.\Run-OnSharePoint.ps1 -ScriptPath .\tools\Apply-SqlFileOnFarm.ps1 `
  -ScriptArguments '-SqlFile 44_sqlcollector_backup_idempotent.sql -WriteConfirm' `
  -LogFile C:\SharePointMonitoring\tools\apply-sql-farm.log -LogDoneMarker apply-sql-farm-done
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$SqlFile,
    [switch]$WriteConfirm,
    [string]$SqlDir = 'C:\SharePointMonitoring\sql',
    [string]$Server = '192.0.2.6',
    [string]$Database = 'SharePointMonitoring',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\apply-sql-farm.log'
)
$ErrorActionPreference = 'Stop'
function W([string]$m) {
    Write-Host $m
    try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { }
}
trap { W ("!!! 异常: " + $_.Exception.Message); exit 1 }
Set-Content -LiteralPath $LogPath -Value ("# apply-sql-farm " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " file=" + $SqlFile) -Encoding UTF8

if ($SqlFile -notmatch '^[A-Za-z0-9_\-\.]+\.sql$') { throw "SqlFile 只接受文件名（不含路径/空格）：$SqlFile" }
$path = Join-Path $SqlDir $SqlFile
if (-not (Test-Path -LiteralPath $path)) { throw "脚本不存在: $path" }

$lines = Get-Content -LiteralPath $path -Encoding UTF8
$batches = New-Object System.Collections.Generic.List[string]
$current = New-Object System.Collections.Generic.List[string]
foreach ($line in $lines) {
    if ($line.Trim() -match '^(?i)GO\s*$') { $batches.Add(($current -join "`r`n")); $current.Clear() }
    else { $current.Add($line) }
}
if ($current.Count -gt 0) { $batches.Add(($current -join "`r`n")) }
$batches = @($batches | Where-Object { $_.Trim().Length -gt 0 })
W ("批次数 = " + $batches.Count)
if (-not $WriteConfirm) { W "未加 -WriteConfirm：dry-run"; foreach ($b in $batches) { W ("  " + ($b -split "`r?`n" | Where-Object { $_.Trim() } | Select-Object -First 1)) }; W "apply-sql-farm-done"; exit 0 }

Add-Type -AssemblyName System.Data
$cs = "Server=$Server;Database=$Database;Integrated Security=True;TrustServerCertificate=True;Encrypt=False"
$cn = New-Object System.Data.SqlClient.SqlConnection $cs
$cn.Open()
try {
    $who = $cn.CreateCommand()
    $who.CommandText = "SELECT SUSER_SNAME() AS login_name, IS_SRVROLEMEMBER('sysadmin') AS is_sysadmin"
    $rd = $who.ExecuteReader()
    if ($rd.Read()) { W ("执行身份: " + $rd["login_name"] + "  sysadmin=" + $rd["is_sysadmin"]) }
    $rd.Close()

    # PRINT 会走 InfoMessage（严重级别 0-10）；真错误照常抛异常。
    $cn.add_InfoMessage([System.Data.SqlClient.SqlInfoMessageEventHandler] {
            param($sender, $e)
            foreach ($m in $e.Errors) { W ("  [PRINT] " + $m.Message) }
        })

    for ($i = 0; $i -lt $batches.Count; $i++) {
        $cmd = $cn.CreateCommand()
        $cmd.CommandText = $batches[$i]
        $cmd.CommandTimeout = 300
        try {
            $affected = $cmd.ExecuteNonQuery()
            W ("  批 {0,2}/{1} OK（受影响 {2} 行）" -f ($i + 1), $batches.Count, $affected)
        } catch {
            W ("!!! 批 {0}/{1} 失败: {2}" -f ($i + 1), $batches.Count, $_.Exception.Message)
            throw
        } finally { $cmd.Dispose() }
    }
} finally { $cn.Close(); $cn.Dispose() }
W "apply-sql-farm-done"
