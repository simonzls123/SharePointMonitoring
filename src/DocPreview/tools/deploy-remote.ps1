<#
.SYNOPSIS
把 DocPreview 部署到目标机（默认 192.0.2.3），并注册成 Windows 服务。

.DESCRIPTION
  1) 本机 dotnet publish（可选带私有 LibreOffice Runtime）
  2) robocopy 到目标机 C:\WebApps\DocPreview（独立目录，绝不放进 SharePoint 管理目录）
  3) 写入目标机 appsettings.json（API Key / 白名单 / 端口由参数决定）
  4) sc create/update DocPreview 服务并启动（也可 -AsScheduledTask 改用计划任务）
  5) 等 /health 返回并打印

.EXAMPLE
  ./deploy-remote.ps1 -ApiKeysJson '{"<key>":"archive"}' -UrlPrefix http://+:5188
#>
[CmdletBinding()]
param(
    [string]$TargetHost = '192.0.2.3',
    [string]$RemoteDir = 'C:\WebApps\DocPreview',
    [int]$Port = 5188,
    [string]$ServiceName = 'DocPreview',
    [string]$ApiKeysJson = '{"dev-key-change-me":"archive"}',
    [string]$AllowedHostsJson = '["192.0.2.3","127.0.0.1","localhost"]',
    [string]$WebBaseUrl = '',              # 非空则用于健康检查，例如 http://192.0.2.3:5188
    [switch]$WithLibreOffice,
    [string]$LibreOfficeRuntime = 'D:\code\SharePointMonitoring\output\lo-runtime',
    [switch]$SkipPublish,
    [switch]$SkipRuntimeCopy
)

$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..\..')).Path
$publishDir = Join-Path $repo 'output\docpreview-publish'
$uncRoot = "\\$TargetHost\c$\" + ($RemoteDir -replace '^[A-Za-z]:\\', '')

if (-not $SkipPublish) {
    Write-Host '1/5 本机发布…'
    & (Join-Path $PSScriptRoot 'build.ps1') -OutDir $publishDir | Out-Host
}

Write-Host "2/5 复制产物到 $uncRoot …"
New-Item -ItemType Directory -Path $uncRoot -Force | Out-Null
# /MIR 会同步删除目标多余文件；这里刻意**不用** /MIR，避免误删目标机的 runtime/ 与 logs/
$rc = Start-Process robocopy -ArgumentList @(
    $publishDir, $uncRoot, '/E', '/NFL', '/NDL', '/NJH', '/NJS', '/R:2', '/W:2',
    '/XF', 'appsettings.json'          # 目标机配置不被覆盖
) -Wait -PassThru -WindowStyle Hidden
if ($rc.ExitCode -ge 8) { throw "robocopy 失败，exit=$($rc.ExitCode)" }

Write-Host '3/5 写入目标机 appsettings.json …'
$settings = [ordered]@{
    Logging = @{
        LogLevel = @{ Default = 'Information'; 'Microsoft.AspNetCore' = 'Warning'; 'System.Net.Http.HttpClient' = 'Warning' }
    }
    AllowedHosts = '*'
    Preview     = [ordered]@{
        ApiKeys                = ($ApiKeysJson | ConvertFrom-Json)
        AllowedHosts           = ($AllowedHostsJson | ConvertFrom-Json)
        MaxBytes               = 314572800
        MaxConcurrentStreams   = 32
        SessionTtlSeconds      = 1800
        MaxSessionTtlSeconds   = 28800
        EditEnabled            = $true
        AuditPath              = 'logs/audit'
        UpstreamTimeoutSeconds = 120
    }
    Conversion  = [ordered]@{
        Enabled          = $true
        SofficePath      = 'runtime/libreoffice/program/soffice.com'
        CacheRoot        = 'cache/convert'
        TempRoot         = 'temp'
        MaxConcurrent    = 2
        TimeoutSeconds   = 120
        SingleFlight     = $true
        QueueLimit       = 64
        CacheRetentionDays = 30
    }
    Repair      = [ordered]@{ Enabled = $true; SalvageMaxBytes = 16777216 }
    Urls        = "http://+:$Port"
}
$settings | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $uncRoot 'appsettings.json') -Encoding UTF8

if ($WithLibreOffice -and -not $SkipRuntimeCopy) {
    Write-Host '4/5 复制私有 LibreOffice Runtime（约 1.1GB，慢）…'
    $target = Join-Path $uncRoot 'runtime\libreoffice'
    if (-not (Test-Path (Join-Path $target 'program\soffice.com'))) {
        New-Item -ItemType Directory -Path $target -Force | Out-Null
        foreach ($name in 'program', 'share', 'presets', 'Fonts') {
            $src = Join-Path $LibreOfficeRuntime $name
            if (Test-Path $src) {
                $rc2 = Start-Process robocopy -ArgumentList @($src, (Join-Path $target $name), '/E', '/NFL', '/NDL', '/NJH', '/NJS', '/R:2', '/W:2') -Wait -PassThru -WindowStyle Hidden
                if ($rc2.ExitCode -ge 8) { throw "复制 $name 失败，exit=$($rc2.ExitCode)" }
            }
        }
    } else {
        Write-Host '   目标机已有 LibreOffice Runtime，跳过'
    }
} else {
    Write-Host '4/5 跳过 LibreOffice Runtime'
}

Write-Host "5/5 注册并启动 Windows 服务 $ServiceName …"
$password = $env:ARCHIVE_REMOTE_PASSWORD
if (-not $password) { throw '缺少环境变量 ARCHIVE_REMOTE_PASSWORD（远程建服务需要管理员凭据）' }
$remoteLog = 'C:\SharePointMonitoring\tools\docpreview-install.log'
& (Join-Path $repo 'tools\Run-OnSharePoint.ps1') `
    -ScriptPath (Join-Path $PSScriptRoot 'remote\DocPreview-InstallService.ps1') `
    -ScriptArguments "-AppDir `"$RemoteDir`" -ServiceName $ServiceName -LogFile `"$remoteLog`"" `
    -LogFile $remoteLog -TimeoutSeconds 300 | Out-Host

if ($WebBaseUrl) {
    Write-Host "健康检查 $WebBaseUrl/health …"
    $deadline = (Get-Date).AddSeconds(120)
    while ((Get-Date) -lt $deadline) {
        Start-Sleep -Seconds 3
        try {
            $health = Invoke-RestMethod "$WebBaseUrl/health" -TimeoutSec 5
            $health | ConvertTo-Json -Depth 5
            exit 0
        } catch { }
    }
    Write-Warning '目标机 /health 未就绪'
    exit 1
}
