<#
.SYNOPSIS
把前端（wwwroot）恢复到现场 API 目录，并从指定目录取源（默认取最近一个含 wwwroot 的 Api* 目录）。

.DESCRIPTION
用途：回滚/前进过程中如果现场目录丢了 wwwroot（历史部署脚本"搬走"而非"复制"导致），
本脚本把前端补回去，避免"API 能起但 Web 控制台 404"。
只复制，不删除；覆盖前会先把现有 wwwroot 改名保留。

.EXAMPLE
.\Restore-CenterWebRoot.ps1                       # 自动找源
.\Restore-CenterWebRoot.ps1 -SourceDir C:\SharePointMonitoring\Api.pre-rollback-20260922-060023
#>
[CmdletBinding()]
param(
    [string]$ApiDir = 'C:\SharePointMonitoring\Api',
    [string]$SourceDir = '',
    [string]$PoolName = 'MonitoringCenterPool',
    [string]$HealthUrl = 'http://127.0.0.1:5000/health',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\restore-webroot.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    Write-Host $m
    try { Add-Content -LiteralPath $LogPath -Value ("[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m) -Encoding UTF8 } catch { }
}
Set-Content -LiteralPath $LogPath -Value ("# 恢复前端 wwwroot " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8

if (-not $SourceDir) {
    $candidates = Get-ChildItem 'C:\SharePointMonitoring' -Directory -Filter 'Api*' |
        Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName 'wwwroot\index.html') } |
        Sort-Object LastWriteTime -Descending
    $SourceDir = $candidates[0].FullName
}
if (-not (Test-Path -LiteralPath (Join-Path $SourceDir 'wwwroot\index.html'))) { throw "源目录没有 wwwroot\index.html：$SourceDir" }
W ("源：{0}（{1}）" -f $SourceDir, (Get-Item -LiteralPath $SourceDir).LastWriteTime)

$target = Join-Path $ApiDir 'wwwroot'
if (Test-Path -LiteralPath $target) {
    $keep = "$target.before-restore-" + (Get-Date -Format 'yyyyMMdd-HHmmss')
    W ("现有 wwwroot 改名保留：{0}" -f $keep)
    Move-Item -LiteralPath $target -Destination $keep -ErrorAction SilentlyContinue
}
W ("复制 {0}\wwwroot -> {1}" -f $SourceDir, $target)
Copy-Item -LiteralPath (Join-Path $SourceDir 'wwwroot') -Destination $target -Recurse -Force
$n = (Get-ChildItem -LiteralPath $target -Recurse -File -ErrorAction SilentlyContinue).Count
W ("完成：{0} 个文件" -f $n)
W ("index.html 存在：{0}" -f (Test-Path -LiteralPath (Join-Path $target 'index.html')))

# ★ 必须回收应用池（2026-09-22 实测）：静态文件中间件在启动时缓存了"wwwroot 不存在"，
#   只复制文件不回收 -> GET / 仍然 404；回收后立刻 200。
W ("回收应用池 {0}" -f $PoolName)
try { Import-Module WebAdministration -ErrorAction Stop; Restart-WebAppPool -Name $PoolName -ErrorAction Stop; W "已回收（WebAdministration）" }
catch { & "$env:windir\system32\inetsrv\appcmd.exe" recycle apppool /apppool.name:$PoolName | ForEach-Object { W ("  appcmd> " + $_) } }
Start-Sleep -Seconds 12

foreach ($u in @('http://127.0.0.1:5000/', $HealthUrl)) {
    try { $r = Invoke-WebRequest $u -UseBasicParsing -TimeoutSec 20; W ("{0} -> {1} 长度={2}" -f $u, $r.StatusCode, $r.RawContentLength) }
    catch { W ("{0} -> FAIL {1}" -f $u, $_.Exception.Message) }
}
try {
    $idx = Invoke-WebRequest 'http://127.0.0.1:5000/index.html' -UseBasicParsing -TimeoutSec 20
    W ("/index.html -> {0} 长度={1}" -f $idx.StatusCode, $idx.RawContentLength)
} catch { W ("/index.html -> FAIL " + $_.Exception.Message) }
W "restore-webroot-done"
