<#
.SYNOPSIS
把 DocPreview 发布并部署到目标机的 **IIS 站点**（当前生产形态），然后回收站点并自检。

.DESCRIPTION
  与 deploy-remote.ps1 的区别：那个是"注册 Windows 服务"的形态；本脚本走 IIS：
    publish → robocopy → 写 appsettings.json（跳过覆盖现有配置时可 -KeepConfig）
    → 目标机 stop/start IIS 站点 + 回收应用池 → 本机轮询 /health

.EXAMPLE
  ./deploy-iis.ps1 -TargetHost 192.0.2.3 -WebBaseUrl http://192.0.2.3:8080
#>
[CmdletBinding()]
param(
    [string]$TargetHost = '192.0.2.3',
    [string]$RemoteDir = 'C:\WebApps\DocPreview',
    [string]$SiteName = 'DocPreview',
    [string]$AppPoolName = 'DocPreviewPool',
    [string]$WebBaseUrl = '',
    [switch]$SkipPublish,
    [switch]$KeepConfig
)

$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..\..')).Path
$publishDir = Join-Path $repo 'output\docpreview-publish'
$uncRoot = "\\$TargetHost\c$\" + ($RemoteDir -replace '^[A-Za-z]:\\', '')

if (-not $SkipPublish) {
    Write-Host '1/4 发布…'
    & (Join-Path $PSScriptRoot 'build.ps1') -OutDir $publishDir | Out-Host
}

Write-Host "2/4 复制产物到 $uncRoot …"
New-Item -ItemType Directory -Path $uncRoot -Force | Out-Null

# 关键：in-process 托管下 w3wp 会锁住 DocPreview.dll / DocPreview.exe，
# 必须先停站点与应用池，否则 robocopy 会以 exit=8/11 失败（文件被占用）。
$password = $env:ARCHIVE_REMOTE_PASSWORD
if (-not $password) { throw '缺少环境变量 ARCHIVE_REMOTE_PASSWORD' }
$stopLog = 'C:\SharePointMonitoring\tools\docpreview-stop.log'
& (Join-Path $repo 'tools\Run-OnSharePoint.ps1') `
    -ScriptPath (Join-Path $PSScriptRoot 'remote\DocPreview-RecycleSite.ps1') `
    -ScriptArguments "-SiteName $SiteName -AppPoolName $AppPoolName -Stop -LogFile `"$stopLog`"" `
    -LogFile $stopLog -TimeoutSeconds 300 | Out-Host

$rc = Start-Process robocopy -ArgumentList @(
    $publishDir, $uncRoot, '/E', '/NFL', '/NDL', '/NJH', '/NJS', '/R:2', '/W:2',
    '/XF', 'appsettings.json', 'web.config'
) -Wait -PassThru -WindowStyle Hidden
if ($rc.ExitCode -ge 8) { throw "robocopy 失败，exit=$($rc.ExitCode)" }
Write-Host '   （web.config / appsettings.json 保持目标机现状，避免覆盖已调好的 IIS 配置）'

if (-not $KeepConfig) {
    Write-Host '3/4 启动 IIS 站点…'
    $remoteLog = 'C:\SharePointMonitoring\tools\docpreview-recycle.log'
    & (Join-Path $repo 'tools\Run-OnSharePoint.ps1') `
        -ScriptPath (Join-Path $PSScriptRoot 'remote\DocPreview-RecycleSite.ps1') `
        -ScriptArguments "-SiteName $SiteName -AppPoolName $AppPoolName -LogFile `"$remoteLog`"" `
        -LogFile $remoteLog -TimeoutSeconds 600 | Out-Host
} else {
    Write-Host '3/4 跳过回收'
}

if ($WebBaseUrl) {
    Write-Host "4/4 健康检查 $WebBaseUrl/health …"
    $deadline = (Get-Date).AddSeconds(120)
    while ((Get-Date) -lt $deadline) {
        Start-Sleep -Seconds 3
        try {
            $health = Invoke-RestMethod "$WebBaseUrl/health" -TimeoutSec 6
            $health | ConvertTo-Json -Depth 5
            exit 0
        } catch { }
    }
    Write-Warning '目标机 /health 未就绪'
    exit 1
}
