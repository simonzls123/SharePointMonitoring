<#
.SYNOPSIS
把本机仓库源码同步到 SharePoint 服务器上的构建副本（\\<host>\c$\SharePointMonitoring\_src）。

.DESCRIPTION
Local SDK 是 9，Agent/API 目标 net10 / net472，必须在服务器上构建。
本工具只同步"构建需要的东西"：src\、tests\、解决方案文件与 Directory.Build.props，
不碰 bin/obj（由服务器自己生成），也不动 sql\（SQL 脚本按需单独投送）。
带上 tests\ 是因为 net10 测试项目本地（SDK 9）建不了，只能在服务器上跑（tools\Run-FarmTests.ps1）。

.EXAMPLE
.\Sync-SourceToFarm.ps1
#>
[CmdletBinding()]
param(
    [string]$LocalRoot = (Split-Path -Parent $PSScriptRoot),
    [string]$RemoteHost = $(if ($env:ARCHIVE_REMOTE_HOST) { $env:ARCHIVE_REMOTE_HOST } else { '192.0.2.3' }),
    [string]$RemoteShare = 'c$',
    [string]$RemoteRoot = 'C:\SharePointMonitoring\_src',
    # DocPreview\web 是本地内置前端依赖（4800+ 文件 / 575MB），本机→服务器走 SMB 要十几分钟。
    # 它不参与 Agent/API 构建，默认不同步；服务器上已有一份（需要时单独推）。
    [string[]]$ExcludeProjects = @('DocPreview')
)
$ErrorActionPreference = 'Stop'
$relative = $RemoteRoot -replace '^[A-Za-z]:\\', ''
$uncRoot = "\\$RemoteHost\$RemoteShare\$relative"
if (-not (Test-Path -LiteralPath $uncRoot)) { New-Item -ItemType Directory -Path $uncRoot -Force | Out-Null }

Write-Host "同步 $LocalRoot\src -> $uncRoot\src（跳过：$($ExcludeProjects -join ', ')）"
$xd = @('bin', 'obj', '.vs', 'TestResults', 'node_modules') + $ExcludeProjects
$sw = [Diagnostics.Stopwatch]::StartNew()
& robocopy (Join-Path $LocalRoot 'src') (Join-Path $uncRoot 'src') /E /XD @xd /NFL /NDL /NJH /NJS /NP /MT:16 | Out-Null
$code = $LASTEXITCODE
Write-Host ("robocopy src 退出码 {0}（0-7 为成功），耗时 {1:N1}s" -f $code, $sw.Elapsed.TotalSeconds)
if ($code -ge 8) { throw "robocopy 失败：$code" }

$props = Join-Path $LocalRoot 'Directory.Build.props'
if (Test-Path -LiteralPath $props) {
    Copy-Item -LiteralPath $props -Destination (Join-Path $uncRoot 'Directory.Build.props') -Force
    Write-Host "已同步 Directory.Build.props"
}

# 单元测试也要同步：net10 测试项目本机（SDK 9）建不了，只能在服务器上跑
# （tools\Run-FarmTests.ps1）。之前只同步 src → 服务器上 dotnet test 直接"找不到测试项目"。
if (Test-Path -LiteralPath (Join-Path $LocalRoot 'tests')) {
    $sw2 = [Diagnostics.Stopwatch]::StartNew()
    & robocopy (Join-Path $LocalRoot 'tests') (Join-Path $uncRoot 'tests') /E /XD @('bin', 'obj', '.vs', 'TestResults') /NFL /NDL /NJH /NJS /NP /MT:16 | Out-Null
    $code2 = $LASTEXITCODE
    Write-Host ("robocopy tests 退出码 {0}（0-7 为成功），耗时 {1:N1}s" -f $code2, $sw2.Elapsed.TotalSeconds)
    if ($code2 -ge 8) { throw "robocopy tests 失败：$code2" }
    $sln = Join-Path $LocalRoot 'SharePointMonitoring.sln'
    if (Test-Path -LiteralPath $sln) { Copy-Item -LiteralPath $sln -Destination (Join-Path $uncRoot 'SharePointMonitoring.sln') -Force; Write-Host '已同步 SharePointMonitoring.sln' }
}

# sql\ 与 scripts\ 也要同步：两者都有"仓库布局相关"的单元测试
# （SqlCollectorDirectSqlScriptTests 会读 sql\44… 与 scripts\Grant-SqlCollector.ps1），
# 之前 _src 里没有这两个目录，服务器上跑测试必然失败（明明仓库里是好的）。
foreach ($sub in @('sql', 'scripts')) {
    $local = Join-Path $LocalRoot $sub
    if (-not (Test-Path -LiteralPath $local)) { continue }
    & robocopy $local (Join-Path $uncRoot $sub) /E /NFL /NDL /NJH /NJS /NP /MT:16 | Out-Null
    Write-Host ("已同步 {0}\（robocopy 退出码 {1}）" -f $sub, $LASTEXITCODE)
}

# 测试夹具：Archive.Core.Tests 里有用例要读 docs\功能介绍.docx（真实 OOXML 归档保真度验证）。
# 之前不同步 docs\ → 在服务器上跑全套时该用例必然报 "Missing Word sample"（明明仓库里是好的）。
# 只同步这一个文件（docs\ 下还有大体积的报告文档，不必同步）。
$fixture = Join-Path $LocalRoot 'docs\功能介绍.docx'
if (Test-Path -LiteralPath $fixture) {
    $fixtureDir = Join-Path $uncRoot 'docs'
    if (-not (Test-Path -LiteralPath $fixtureDir)) { New-Item -ItemType Directory -Path $fixtureDir -Force | Out-Null }
    Copy-Item -LiteralPath $fixture -Destination (Join-Path $fixtureDir '功能介绍.docx') -Force
    Write-Host '已同步测试夹具 docs\功能介绍.docx'
}

# 预览"损坏样本"（web\public\samples-broken，几天前由 make-broken-samples.py 生成、.gitignore 忽略）
# 是 ArchivePreviewTests 端到端用例的必要输入；不同步 → 服务器上该用例必然失败（"没找到损坏样本目录"）。
$brokenSamples = Join-Path $LocalRoot 'web\public\samples-broken'
if (Test-Path -LiteralPath $brokenSamples) {
    $dest = Join-Path $uncRoot 'web\public\samples-broken'
    New-Item -ItemType Directory -Force -Path $dest | Out-Null
    Copy-Item -Path (Join-Path $brokenSamples '*') -Destination $dest -Force
    Write-Host ("已同步 web\public\samples-broken（{0} 个文件）" -f @(Get-ChildItem $dest -File).Count)
}

$changed = Get-ChildItem -LiteralPath (Join-Path $uncRoot 'src') -Recurse -Include *.cs -File |
    Sort-Object LastWriteTime -Descending | Select-Object -First 5 |
    ForEach-Object { "  {0:MM-dd HH:mm}  {1}" -f $_.LastWriteTime, $_.FullName.Replace($uncRoot + '\src\', '') }
Write-Host "远端最近的源码文件："
$changed | ForEach-Object { Write-Host $_ }
Write-Host "sync-source-to-farm-done"
