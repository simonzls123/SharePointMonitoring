<#
.SYNOPSIS
在中心服务器上构建并就地升级 API（IIS 站点 SharePointMonitoring）。

.DESCRIPTION
Build-CenterApi.ps1 产出 C:\SharePointMonitoring\_build\api-<时间戳>，本脚本取最新的那个
交给 Deploy-CenterApiIis.ps1（保留现场 appsettings/web.config/wwwroot）。
先在服务器上构建是因为本机只有 SDK 9，而 API 目标 net10.0。
#>
[CmdletBinding()]
param(
    [string]$OutRoot = 'C:\SharePointMonitoring\_build',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\build-deploy-center-api.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    Write-Host $m
    try { Add-Content -LiteralPath $LogPath -Value ("[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m) -Encoding UTF8 } catch { }
}
Set-Content -LiteralPath $LogPath -Value ("# 构建部署中心 API " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8

$before = @(Get-ChildItem -LiteralPath $OutRoot -Directory -Filter 'api-*' -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Name)
& 'C:\SharePointMonitoring\tools\Build-CenterApi.ps1'
$after = @(Get-ChildItem -LiteralPath $OutRoot -Directory -Filter 'api-*' -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending)
$stage = $after | Select-Object -First 1
if (-not $stage) { W "!!! 没有找到 api-* 产物目录"; exit 1 }
W ("构建产物：{0}（新增 {1} 个目录）" -f $stage.FullName, ($after.Count - $before.Count))
if (-not (Test-Path -LiteralPath (Join-Path $stage.FullName 'Monitoring.Api.dll'))) { W "!!! 产物缺少 Monitoring.Api.dll"; exit 1 }

& 'C:\SharePointMonitoring\tools\Deploy-CenterApiIis.ps1' -StageDir $stage.FullName
W "build-deploy-center-api-done"
