[CmdletBinding()]
param(
    [string]$OutputRoot = "",
    [string]$Version = "1.0.0",
    [switch]$SkipBuild,
    [switch]$NoZip
)

$ErrorActionPreference = "Stop"
$repo = (Resolve-Path (Join-Path $PSScriptRoot "..\..\..")).Path
$rustRoot = Join-Path $repo "src\DocPreview.Rust"
$officeRoot = Join-Path $repo "src\DMDOffice"
$legacyRoot = Join-Path $repo "src\DocPreview"

if ([string]::IsNullOrWhiteSpace($OutputRoot)) {
    $OutputRoot = Join-Path $repo "output"
}

if (-not $SkipBuild) {
    Write-Host "1/4 构建 Office 前端..."
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $officeRoot "tools\build-dms.ps1")
    if ($LASTEXITCODE -ne 0) {
        throw "Office 前端构建失败"
    }

    Write-Host "2/4 构建 Rust 网关并执行测试..."
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $rustRoot "tools\build.ps1")
    if ($LASTEXITCODE -ne 0) {
        throw "Rust 网关构建失败"
    }
}

$exe = Join-Path $rustRoot "target\release\docpreview-gateway.exe"
$webRoot = Join-Path $officeRoot "out"
$assetsRoot = Join-Path $officeRoot "public"
$fastViewRoot = Join-Path $legacyRoot "wwwroot"
foreach ($required in @($exe, (Join-Path $webRoot "editor.html"), $assetsRoot, (Join-Path $fastViewRoot "viewer.html"))) {
    if (-not (Test-Path -LiteralPath $required)) {
        throw "构建产物不完整，缺少: $required"
    }
}

if (-not (Test-Path -LiteralPath $OutputRoot)) {
    New-Item -ItemType Directory -Path $OutputRoot -Force | Out-Null
}

$stamp = Get-Date -Format "yyyyMMdd-HHmmss"
$packageName = "DocPreview-Standalone-$Version-$stamp"
$packageRoot = Join-Path $OutputRoot $packageName
$appRoot = Join-Path $packageRoot "app"
$configRoot = Join-Path $appRoot "config"
$sdkRoot = Join-Path $appRoot "sdk"
$licenseRoot = Join-Path $packageRoot "licenses"
$deployRoot = Join-Path $packageRoot "deploy"

foreach ($directory in @($appRoot, $configRoot, $sdkRoot, $licenseRoot, $deployRoot)) {
    New-Item -ItemType Directory -Path $directory -Force | Out-Null
}

Write-Host "3/4 组装独立运行目录..."
Copy-Item -LiteralPath $exe -Destination (Join-Path $appRoot "docpreview-gateway.exe")
Copy-Item -LiteralPath $webRoot -Destination (Join-Path $appRoot "web") -Recurse
Copy-Item -LiteralPath $assetsRoot -Destination (Join-Path $appRoot "assets") -Recurse
Copy-Item -LiteralPath $fastViewRoot -Destination (Join-Path $appRoot "fast-view") -Recurse
Copy-Item -Path (Join-Path $rustRoot "config\*") -Destination $configRoot -Recurse
Copy-Item -Path (Join-Path $rustRoot "sdk\*") -Destination $sdkRoot -Recurse
Copy-Item -Path (Join-Path $PSScriptRoot "*.ps1") -Destination $deployRoot
Copy-Item -LiteralPath (Join-Path $officeRoot "LICENSE.txt") -Destination $licenseRoot
Copy-Item -LiteralPath (Join-Path $officeRoot "THIRD_PARTY_NOTICES.md") -Destination $licenseRoot
Copy-Item -LiteralPath (Join-Path $PSScriptRoot "README.md") -Destination (Join-Path $packageRoot "README.md")

$manifest = [ordered]@{
    product = "DocPreview"
    version = $Version
    builtAt = (Get-Date).ToString("o")
    runtime = "Windows x64"
    layout = [ordered]@{
        gateway = "app\docpreview-gateway.exe"
        web = "app\web"
        assets = "app\assets"
        fastView = "app\fast-view"
    }
}
$manifest | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $packageRoot "version.json") -Encoding UTF8

Write-Host "4/4 生成部署包..."
$zip = ""
if (-not $NoZip) {
    $zip = Join-Path $OutputRoot "$packageName.zip"
    Compress-Archive -LiteralPath $packageRoot -DestinationPath $zip -CompressionLevel Optimal -Force
}

Write-Host "部署目录: $packageRoot"
if ($zip) {
    Write-Host "压缩包: $zip"
}
