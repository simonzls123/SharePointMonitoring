<#
.SYNOPSIS
把**归档中心（Monitoring.Api + 前端）**发布并部署到目标机，并在其 appsettings.json 里补上 DocPreview 对接配置。

.DESCRIPTION
  这一步是"归档 ↔ DocPreview 打通"的落地点：
    1) 本机 dotnet publish Monitoring.Api → output/center-stage/api
    2) 本机 npm run build 前端 → output/center-stage/web
    3) 复制到目标机 C:\SharePointMonitoring\stage-center
    4) 目标机执行 tools/Deploy-Center.ps1（先停服务 → 备份 → 铺设 → 起服务 → 健康检查）
    5) 在目标机 appsettings.json 里确保存在 DocPreview 段（BaseUrl/ApiKey/PublicBaseUrl/EditEnabled）

.EXAMPLE
  ARCHIVE_REMOTE_PASSWORD=... ./deploy-center.ps1 -WebBaseUrl http://192.0.2.3:5000
#>
[CmdletBinding()]
param(
    [string]$TargetHost = '192.0.2.3',
    [string]$WebBaseUrl = '',
    [string]$DocPreviewBaseUrl = 'http://192.0.2.3:8080',
    [string]$DocPreviewApiKey = 'REPLACE_WITH_SECRET',
    [string]$CenterPublicBaseUrl = 'http://192.0.2.3:5000',
    [switch]$SkipPublish,
    [switch]$SkipWeb
)

$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..\..')).Path
$stage = Join-Path $repo 'output\center-stage'
$dotnetRoot = Join-Path $env:USERPROFILE '.dotnet'
$dotnet = Join-Path $dotnetRoot 'dotnet.exe'
if (-not (Test-Path $dotnet)) { $dotnet = 'dotnet' }

if (-not $SkipPublish) {
    Write-Host '1/5 发布 Monitoring.Api…'
    foreach ($dir in 'api', 'web') {
        $p = Join-Path $stage $dir
        if (Test-Path $p) { Remove-Item -LiteralPath $p -Recurse -Force }
    }
    & $dotnet publish (Join-Path $repo 'src\Monitoring.Api\Monitoring.Api.csproj') -c Release `
        -o (Join-Path $stage 'api') --nologo -v q
    if ($LASTEXITCODE -ne 0) { throw 'dotnet publish 失败' }
}

if (-not $SkipWeb) {
    Write-Host '2/5 构建前端…'
    Push-Location (Join-Path $repo 'web')
    try {
        npm run build 2>&1 | Select-Object -Last 3 | Out-Host
        if ($LASTEXITCODE -ne 0) { throw '前端构建失败' }
    } finally { Pop-Location }
    $webDst = Join-Path $stage 'web'
    if (Test-Path $webDst) { Remove-Item -LiteralPath $webDst -Recurse -Force }
    New-Item -ItemType Directory -Path $webDst -Force | Out-Null
    Copy-Item (Join-Path $repo 'web\dist\*') $webDst -Recurse -Force
}

Write-Host "3/5 复制到 $TargetHost …"
$uncStage = "\\$TargetHost\c$\SharePointMonitoring\stage-center"
New-Item -ItemType Directory -Path $uncStage -Force | Out-Null
$rc = Start-Process robocopy -ArgumentList @($stage, $uncStage, '/E', '/NFL', '/NDL', '/NJH', '/NJS', '/R:2', '/W:2') -Wait -PassThru -WindowStyle Hidden
if ($rc.ExitCode -ge 8) { throw "robocopy 失败 exit=$($rc.ExitCode)" }

$password = $env:ARCHIVE_REMOTE_PASSWORD
if (-not $password) { throw '缺少环境变量 ARCHIVE_REMOTE_PASSWORD' }

Write-Host '4/5 在目标机执行 Deploy-Center…'
$deployLog = 'C:\SharePointMonitoring\tools\deploy-center.run.log'
& (Join-Path $repo 'tools\Run-OnSharePoint.ps1') `
    -ScriptPath (Join-Path $repo 'tools\Deploy-Center.ps1') `
    -ScriptArguments "-Action deploy -StageDir C:\SharePointMonitoring\stage-center" `
    -LogFile $deployLog -TimeoutSeconds 900 | Out-Host

Write-Host '5/5 补 DocPreview 对接配置…'
$patch = Join-Path $PSScriptRoot 'remote\Center-EnsureDocPreviewConfig.ps1'
$patchLog = 'C:\SharePointMonitoring\tools\center-docpreview-config.log'
& (Join-Path $repo 'tools\Run-OnSharePoint.ps1') `
    -ScriptPath $patch `
    -ScriptArguments "-BaseUrl $DocPreviewBaseUrl -ApiKey $DocPreviewApiKey -PublicBaseUrl $CenterPublicBaseUrl" `
    -LogFile $patchLog -TimeoutSeconds 300 | Out-Host

if ($WebBaseUrl) {
    Write-Host "健康检查 $WebBaseUrl/health …"
    foreach ($i in 1..20) {
        Start-Sleep -Seconds 3
        try {
            $h = Invoke-RestMethod "$WebBaseUrl/health" -TimeoutSec 6
            Write-Host ("health=" + $h.status)
            exit 0
        } catch { }
    }
    Write-Warning '中心 /health 未就绪'
    exit 1
}
