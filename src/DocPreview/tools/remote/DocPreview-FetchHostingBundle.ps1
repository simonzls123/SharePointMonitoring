<#
.SYNOPSIS
在目标机上直接下载 .NET Hosting Bundle（112MB），避免走慢速 SMB 推送。
#>
[CmdletBinding()]
param(
    [string]$AppDir = 'C:\WebApps\DocPreview',
    [string]$Url = 'https://builds.dotnet.microsoft.com/dotnet/aspnetcore/Runtime/10.0.10/dotnet-hosting-10.0.10-win.exe',
    [string]$LogFile = 'C:\SharePointMonitoring\tools\docpreview-hbfetch.log'
)

$ErrorActionPreference = 'Stop'
$lines = New-Object System.Collections.Generic.List[string]
function Say([string]$text) { $lines.Add($text) | Out-Null; Write-Host $text }

try {
    $dir = Join-Path $AppDir '.installers'
    New-Item -ItemType Directory -Path $dir -Force | Out-Null
    $exe = Join-Path $dir (Split-Path $Url -Leaf)
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    $sw = [Diagnostics.Stopwatch]::StartNew()
    Invoke-WebRequest -Uri $Url -OutFile $exe -UseBasicParsing -TimeoutSec 3600
    $sw.Stop()
    Say ("下载完成 {0:N1} MB，用时 {1:N0}s → {2}" -f ((Get-Item $exe).Length / 1MB), $sw.Elapsed.TotalSeconds, $exe)
} catch {
    Say ("!! 失败：" + $_.Exception.Message)
} finally {
    Say 'done'
    $lines | Set-Content -LiteralPath $LogFile -Encoding UTF8
}
