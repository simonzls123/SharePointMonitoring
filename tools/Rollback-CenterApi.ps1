<#
.SYNOPSIS
中心 API 回滚演练/实操：把现场目录换成指定备份，并**保留当前目录**（不删），随后做健康检查。

.DESCRIPTION
与 Deploy-CenterApiIis.ps1 的"回退方式"一致，但更安全：
  停池 → 现场 Api 改名为 Api.pre-rollback-<时间戳>（**不删除**）→ 备份目录改名成 Api → 起池 → /health 校验。
回滚后如果还要前进，直接再跑一次 Deploy-CenterApiIis.ps1 即可（它会自动把当前目录再备份一份）。

.EXAMPLE
.\Rollback-CenterApi.ps1 -BackupDir C:\SharePointMonitoring\Api.bak-20260922-052347
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$BackupDir,
    [string]$ApiDir = 'C:\SharePointMonitoring\Api',
    [string]$PoolName = 'MonitoringCenterPool',
    [string]$HealthUrl = 'http://127.0.0.1:5000/health',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\rollback-center-api.log',
    [int]$HealthTimeoutSeconds = 90
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}
Set-Content -LiteralPath $LogPath -Value ("# 回滚演练 " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8

$root = [System.IO.Path]::GetFullPath('C:\SharePointMonitoring').TrimEnd('\')
function Assert-UnderRoot([string]$p) {
    $full = [System.IO.Path]::GetFullPath($p).TrimEnd('\')
    if (-not $full.StartsWith($root + '\', [StringComparison]::OrdinalIgnoreCase)) { throw "拒绝操作 $root 之外的目标：$full" }
    return $full
}
$api = Assert-UnderRoot $ApiDir
$bak = Assert-UnderRoot $BackupDir
if (-not (Test-Path -LiteralPath (Join-Path $bak 'Monitoring.Api.dll'))) { throw "备份目录缺少 Monitoring.Api.dll：$bak" }
if (-not (Test-Path -LiteralPath $api)) { throw "现场目录不存在：$api" }

W ("回滚源：{0}" -f $bak)
W ("  备份时间：{0}" -f (Get-Item -LiteralPath $bak).LastWriteTime)
W ("  wwwroot 存在：{0}" -f (Test-Path -LiteralPath (Join-Path $bak 'wwwroot')))

W "停应用池 $PoolName"
try { Import-Module WebAdministration -ErrorAction Stop; Stop-WebAppPool -Name $PoolName -ErrorAction Stop; W "已停止（WebAdministration）" }
catch { & "$env:windir\system32\inetsrv\appcmd.exe" stop apppool /apppool.name:$PoolName | ForEach-Object { W "  appcmd> $_" } }
Start-Sleep -Seconds 3

# 停池后可能还有 w3wp 锁着目录
foreach ($p in (Get-CimInstance Win32_Process -ErrorAction SilentlyContinue)) {
    if ($p.ProcessId -eq $PID) { continue }
    if ($p.CommandLine -and $p.CommandLine -like "*$api*") { W ("清理残留进程 PID={0}" -f $p.ProcessId); Stop-Process -Id $p.ProcessId -Force -ErrorAction SilentlyContinue }
}
Start-Sleep -Seconds 2

$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$aside = "$api.pre-rollback-$stamp"
W ("现场目录改名保留：{0} -> {1}（不删除）" -f $api, $aside)
Move-Item -LiteralPath $api -Destination $aside -ErrorAction Stop
W ("备份目录改名上位：{0} -> {1}" -f $bak, $api)
Move-Item -LiteralPath $bak -Destination $api -ErrorAction Stop

# ★ 前端兜底（2026-09-22 回滚演练实测）：老备份目录里可能**没有 wwwroot**（早期部署脚本是"搬走"而非"复制"），
#   那样回滚后 API 能起、但 Web 控制台 404。此时从"刚退下来的现场目录"补一份前端过去。
$liveWww = Join-Path $api 'wwwroot'
$asideWww = Join-Path $aside 'wwwroot'
if (-not (Test-Path -LiteralPath $liveWww) -and (Test-Path -LiteralPath $asideWww)) {
    W "备份目录没有 wwwroot → 从现场目录复制前端过去（保证回滚后 Web 控制台可用）"
    Copy-Item -LiteralPath $asideWww -Destination $liveWww -Recurse -Force
}

W "启动应用池"
try { Import-Module WebAdministration -ErrorAction Stop; Start-WebAppPool -Name $PoolName -ErrorAction Stop; W "已启动（WebAdministration）" }
catch { & "$env:windir\system32\inetsrv\appcmd.exe" start apppool /apppool.name:$PoolName | ForEach-Object { W "  appcmd> $_" } }

W "等待 /health ..."
$deadline = (Get-Date).AddSeconds($HealthTimeoutSeconds)
$health = ''
do {
    Start-Sleep -Seconds 4
    try { $r = Invoke-WebRequest $HealthUrl -UseBasicParsing -TimeoutSec 15; $health = "$($r.StatusCode) $(([string]$r.Content).Trim())" } catch { $health = 'FAIL ' + $_.Exception.Message }
    W ("health = {0}" -f $health)
} while ($health -notmatch '^200' -and (Get-Date) -lt $deadline)

$hdr = @{ 'X-User' = 'rollback-check'; 'X-Role' = 'SystemAdmin' }
foreach ($u in @('/api/dashboard/overview', '/api/archive/policies')) {
    try { $r = Invoke-WebRequest ("http://127.0.0.1:5000" + $u) -Headers $hdr -UseBasicParsing -TimeoutSec 20; W ("{0} -> {1}" -f $u, $r.StatusCode) }
    catch { W ("{0} -> FAIL {1}" -f $u, $_.Exception.Message) }
}
W ("前进（回到最新版）方式：Deploy-CenterApiIis.ps1 -StageDir <最新发布目录>")
W ("如需撤销本次回滚：停池 → 删 Api → 把 {0} 改回 Api → 起池" -f $aside)
W "rollback-center-api-done"
