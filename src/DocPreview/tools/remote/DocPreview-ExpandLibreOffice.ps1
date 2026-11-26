<#
.SYNOPSIS
目标机上解压 lo-runtime.zip 到 <AppDir>\runtime\libreoffice 并自检。
#>
[CmdletBinding()]
param(
    [string]$AppDir = 'C:\WebApps\DocPreview',
    [string]$LogFile = 'C:\SharePointMonitoring\tools\docpreview-loruntime.log'
)

$ErrorActionPreference = 'Stop'
$lines = New-Object System.Collections.Generic.List[string]
function Say([string]$text) { $lines.Add($text) | Out-Null; Write-Host $text }

try {
    $zip = Join-Path $AppDir 'lo-runtime.zip'
    $target = Join-Path $AppDir 'runtime\libreoffice'
    Say "== 解压 LibreOffice Runtime $(Get-Date -Format 'HH:mm:ss') =="
    if (-not (Test-Path $zip)) { throw "找不到 $zip" }

    if (Test-Path (Join-Path $target 'program\soffice.com')) {
        Say '目标已存在，跳过解压'
    } else {
        New-Item -ItemType Directory -Path $target -Force | Out-Null
        $sw = [Diagnostics.Stopwatch]::StartNew()
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        [System.IO.Compression.ZipFile]::ExtractToDirectory($zip, $target)
        $sw.Stop()
        Say ("解压完成，用时 {0:N0}s" -f $sw.Elapsed.TotalSeconds)
    }

    $soffice = Join-Path $target 'program\soffice.com'
    if (-not (Test-Path $soffice)) { throw "解压后找不到 $soffice" }
    $version = (& $soffice --version 2>&1 | Out-String).Trim()
    Say "soffice --version => $version"
    Say ("目录大小 {0:N0} MB" -f ((Get-ChildItem $target -Recurse -File | Measure-Object Length -Sum).Sum / 1MB))
} catch {
    Say ("!! 失败：" + $_.Exception.Message)
} finally {
    Say 'done'
    $lines | Set-Content -LiteralPath $LogFile -Encoding UTF8
}
