<#
.SYNOPSIS
DocPreview 一键构建：前端资源 → dotnet publish → （可选）携带私有 LibreOffice Runtime。

.DESCRIPTION
产出目录即为可部署目录：
  <OutDir>\DocPreview.exe / DocPreview.dll / appsettings.json / web.config / wwwroot\
  <OutDir>\runtime\libreoffice\program\soffice.com   ← -WithLibreOffice 时才有

部署到 IIS 子应用时，把 <OutDir> 整个复制到 C:\WebApps\DocPreview 即可（见 PRD §14）。

.EXAMPLE
  ./build.ps1 -OutDir D:\...\output\docpreview-publish -WithLibreOffice
#>
[CmdletBinding()]
param(
    [string]$OutDir = 'D:\code\SharePointMonitoring\output\docpreview-publish',
    [string]$LibreOfficeRuntime = 'D:\code\SharePointMonitoring\output\lo-runtime',
    [switch]$WithLibreOffice,
    [switch]$SkipWeb
)

$ErrorActionPreference = 'Stop'
$project = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$repo = (Resolve-Path (Join-Path $project '..\..')).Path

$root = Join-Path $env:USERPROFILE '.dotnet'
$dotnet = Join-Path $root 'dotnet.exe'
if (-not (Test-Path $dotnet)) { $dotnet = 'dotnet' }

if (-not $SkipWeb) {
    Write-Host '1/4 构建前端资源（拷贝 ooxml / casual 的 ESM 产物）…'
    Push-Location (Join-Path $project 'web')
    try {
        if (-not (Test-Path 'node_modules')) {
            Write-Host '   首次运行，安装前端依赖…'
            npm install --no-audit --no-fund
            if ($LASTEXITCODE -ne 0) { throw 'npm install 失败' }
        }
        node build.mjs
        if ($LASTEXITCODE -ne 0) { throw '前端构建失败' }
    } finally { Pop-Location }
}

Write-Host "2/4 发布到 $OutDir …"
if (Test-Path $OutDir) { Remove-Item -LiteralPath $OutDir -Recurse -Force }
& $dotnet publish (Join-Path $project 'DocPreview.csproj') -c Release -o $OutDir --nologo -v q
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish 失败' }

if (-not (Test-Path (Join-Path $OutDir 'wwwroot\viewer.html'))) {
    throw 'publish 产物里没有 wwwroot\viewer.html —— 前端资源没进去，部署会变成兜底页'
}

if ($WithLibreOffice) {
    Write-Host '3/4 复制私有 LibreOffice Runtime（约 1.1GB，耗时较长）…'
    $target = Join-Path $OutDir 'runtime\libreoffice'
    New-Item -ItemType Directory -Path $target -Force | Out-Null
    # 只带运行时必需的部分：program + share + presets + Fonts；不带 help、不带 MSI 副本
    foreach ($name in 'program', 'share', 'presets', 'Fonts') {
        $source = Join-Path $LibreOfficeRuntime $name
        if (Test-Path $source) {
            Copy-Item $source -Destination $target -Recurse -Force
        }
    }
    Copy-Item (Join-Path $LibreOfficeRuntime 'license.txt') $target -Force -ErrorAction SilentlyContinue
    if (-not (Test-Path (Join-Path $target 'program\soffice.com'))) {
        throw '私有 LibreOffice Runtime 复制不完整（缺少 program\soffice.com）'
    }
} else {
    Write-Host '3/4 跳过 LibreOffice Runtime（加 -WithLibreOffice 才会携带）'
}

Write-Host '4/4 自检…'
$size = (Get-ChildItem $OutDir -Recurse -File | Measure-Object Length -Sum).Sum / 1MB
$hasLo = Test-Path (Join-Path $OutDir 'runtime\libreoffice\program\soffice.com')
Write-Host ("  {0}" -f $OutDir)
Write-Host ("  大小 {0:N0} MB ｜ 私有 LibreOffice：{1} ｜ wwwroot：{2}" -f $size, $hasLo, (Test-Path (Join-Path $OutDir 'wwwroot\viewer.html')))
