<#
.SYNOPSIS
把私有 LibreOffice Runtime 推到目标机（压缩成单文件传输 + 目标机解压）。

.DESCRIPTION
  逐文件 SMB 拷贝 1.1GB 在实测链路上要数小时；压缩成 ~400MB 单文件传输快得多。
  步骤：本机打 zip → 复制 → 目标机计划任务解压到 runtime\libreoffice → 自检 soffice.com。

.EXAMPLE
  ARCHIVE_REMOTE_PASSWORD=... ./push-libreoffice.ps1 -TargetHost 192.0.2.3
#>
[CmdletBinding()]
param(
    [string]$TargetHost = '192.0.2.3',
    [string]$RemoteDir = 'C:\WebApps\DocPreview',
    [string]$SourceRuntime = 'D:\code\SharePointMonitoring\output\lo-runtime',
    [string]$ZipPath = 'D:\code\SharePointMonitoring\output\lo-runtime.zip',
    [switch]$SkipZip
)

$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..\..')).Path
$uncRoot = "\\$TargetHost\c$\" + ($RemoteDir -replace '^[A-Za-z]:\\', '')

if (-not $SkipZip -or -not (Test-Path $ZipPath)) {
    Write-Host "1/4 本机压缩 Runtime（排除 help 与 MSI 副本）→ $ZipPath"
    if (Test-Path $ZipPath) { Remove-Item -LiteralPath $ZipPath -Force }
    $staging = Join-Path $repo 'output\lo-runtime-stage'
    if (Test-Path $staging) { Remove-Item -LiteralPath $staging -Recurse -Force }
    New-Item -ItemType Directory -Path $staging -Force | Out-Null
    foreach ($name in 'program', 'share', 'presets', 'Fonts') {
        $src = Join-Path $SourceRuntime $name
        if (Test-Path $src) { Copy-Item $src -Destination $staging -Recurse -Force }
    }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $sw = [Diagnostics.Stopwatch]::StartNew()
    [System.IO.Compression.ZipFile]::CreateFromDirectory($staging, $ZipPath, [System.IO.Compression.CompressionLevel]::Optimal, $false)
    $sw.Stop()
    Write-Host ("   压缩完成 {0:N0} MB，用时 {1:N0}s" -f ((Get-Item $ZipPath).Length / 1MB), $sw.Elapsed.TotalSeconds)
}

Write-Host '2/4 复制压缩包到目标机…'
New-Item -ItemType Directory -Path $uncRoot -Force | Out-Null
$sw2 = [Diagnostics.Stopwatch]::StartNew()
Copy-Item -LiteralPath $ZipPath -Destination (Join-Path $uncRoot 'lo-runtime.zip') -Force
$sw2.Stop()
$mb = (Get-Item $ZipPath).Length / 1MB
Write-Host ("   {0:N0} MB 用时 {1:N0}s → {2:N2} MB/s" -f $mb, $sw2.Elapsed.TotalSeconds, ($mb / $sw2.Elapsed.TotalSeconds))

Write-Host '3/4 目标机解压…'
$password = $env:ARCHIVE_REMOTE_PASSWORD
if (-not $password) { throw '缺少环境变量 ARCHIVE_REMOTE_PASSWORD' }
$remoteLog = 'C:\SharePointMonitoring\tools\docpreview-loruntime.log'
& (Join-Path $repo 'tools\Run-OnSharePoint.ps1') `
    -ScriptPath (Join-Path $PSScriptRoot 'remote\DocPreview-ExpandLibreOffice.ps1') `
    -ScriptArguments "-AppDir `"$RemoteDir`"" `
    -LogFile $remoteLog -TimeoutSeconds 1800 -TargetHost $TargetHost | Out-Host

Write-Host '4/4 校验…'
$soffice = Join-Path $uncRoot 'runtime\libreoffice\program\soffice.com'
if (Test-Path $soffice) { Write-Host "   OK: $soffice" } else { throw "解压后仍找不到 $soffice" }

Write-Host '重启 DocPreview 服务以启用转换…'
& (Join-Path $PSScriptRoot 'remote-restart.ps1') -TargetHost $TargetHost -ServiceName DocPreview
