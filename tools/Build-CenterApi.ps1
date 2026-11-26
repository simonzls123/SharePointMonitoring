<#
.SYNOPSIS
在中心服务器本地用它的 .NET SDK 构建 API（本机只有 SDK 9，API 目标 net10.0）。

.DESCRIPTION
只读源码、输出到 _build\api-<时间戳>，不碰正在运行的站点。
#>
[CmdletBinding()]
param(
    [string]$SrcDir = 'C:\SharePointMonitoring\_src\src\Monitoring.Api\Monitoring.Api.csproj',
    [string]$OutRoot = 'C:\SharePointMonitoring\_build',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\build-center-api.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    Write-Host $m
    try { Add-Content -LiteralPath $LogPath -Value ("[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m) -Encoding UTF8 } catch { }
}
Set-Content -LiteralPath $LogPath -Value ("# 构建 API " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8

W ("dotnet = " + (& dotnet --version 2>&1))
$out = Join-Path $OutRoot ("api-" + (Get-Date -Format 'yyyyMMdd-HHmmss'))
New-Item -ItemType Directory -Path $out -Force | Out-Null
W "输出目录 $out"
W "开始 publish（net10.0, Release）"
& dotnet publish $SrcDir -c Release -o $out --nologo -v m 2>&1 | ForEach-Object { W ("  " + $_) }
$code = $LASTEXITCODE
W "dotnet publish 退出码 $code"
if (Test-Path -LiteralPath (Join-Path $out 'Monitoring.Api.dll')) { W "OK: 已生成 Monitoring.Api.dll" } else { W "失败: 未生成 Monitoring.Api.dll" }
W "done"
