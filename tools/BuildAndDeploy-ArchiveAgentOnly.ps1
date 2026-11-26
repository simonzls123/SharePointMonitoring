<#
.SYNOPSIS
只重建并部署归档 Agent（SOM），顺带把 StorageRootFallbacks 配好。

.DESCRIPTION
BuildAndDeploy-Agents.ps1 会连带重建另外两个 Agent；只想更新归档 Agent 时用本脚本更快。
顺序：Build-ArchiveAgent.ps1 → 取最新产物 → Deploy-ArchiveAgent.ps1（保留现场配置）
→ 在 archiveagent.config.json 里补 StorageRootFallbacks（若缺）→ 重启服务。
#>
[CmdletBinding()]
param(
    [string]$OutRoot = 'C:\SharePointMonitoring\_build',
    [string]$InstallDir = 'C:\SharePointMonitoring\ArchiveAgent',
    [string]$ServiceName = 'SharePointArchiveAgent',
    [string]$FallbackRoot = 'C:\SharePointMonitoring\Archive',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\build-deploy-archive-agent.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value ("[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m) -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# 重建部署归档 Agent " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8

& 'C:\SharePointMonitoring\tools\Build-ArchiveAgent.ps1'
$stage = Get-ChildItem -LiteralPath $OutRoot -Directory -Filter 'archive-agent-som-*' |
    Sort-Object LastWriteTime -Descending | Select-Object -First 1
if (-not $stage) { W "!!! 没找到归档 Agent 产物"; exit 1 }
if (-not (Test-Path -LiteralPath (Join-Path $stage.FullName 'Archive.Agent.exe'))) { W "!!! 产物缺少 Archive.Agent.exe"; exit 1 }
W ("产物：{0}" -f $stage.FullName)

# 现场事故（2026-09-23，第二农场）：目标机 tools\ 里**没有** Deploy-ArchiveAgent.ps1，
# `& <不存在的脚本>` 在 ErrorActionPreference=Continue 下只打一行错就过去了，
# 于是构建成功、脚本报 done、**线上 exe 一个字节都没换**（人工核对时间戳才发现）。
# 现在：脚本不存在直接失败；部署后再核对"线上 exe 时间戳 == 产物时间戳"，不一致也算失败。
$deployScript = 'C:\SharePointMonitoring\tools\Deploy-ArchiveAgent.ps1'
if (-not (Test-Path -LiteralPath $deployScript)) {
    W ("!!! 目标机缺少 " + $deployScript + "（是不是只投送了本脚本？把 tools\Deploy-ArchiveAgent.ps1 一起传过去）")
    W 'build-deploy-archive-agent-only-done'
    exit 2
}
$stageExe = Get-Item -LiteralPath (Join-Path $stage.FullName 'Archive.Agent.exe')
& $deployScript -StageDir $stage.FullName -InstallDir $InstallDir -ServiceName $ServiceName -ObserveSeconds 25

$installedExe = Get-Item -LiteralPath (Join-Path $InstallDir 'Archive.Agent.exe') -ErrorAction SilentlyContinue
if (-not $installedExe) { W '!!! 部署后找不到线上 Archive.Agent.exe'; W 'build-deploy-archive-agent-only-done'; exit 3 }
if ($installedExe.LastWriteTime -ne $stageExe.LastWriteTime) {
    W ("!!! 部署未生效：线上 exe 时间戳 {0} != 产物 {1}（部署脚本可能没跑成功）" -f $installedExe.LastWriteTime, $stageExe.LastWriteTime)
    W 'build-deploy-archive-agent-only-done'
    exit 4
}
W ("部署校验：线上 exe 时间戳 {0} == 产物，一致" -f $installedExe.LastWriteTime)

# 现场缺陷（2026-09-23）：只比 exe 时间戳**不够** —— 当改动落在类库（如 Archive.Core.dll）时
# exe 根本不会重编译，于是"exe 一致"照样通过，而线上 DLL 还是旧的：
# 实测 farm B 的 Archive.Core.dll 停在 08:00（当天 11:15 的还原修复没上去），
# 而部署脚本一路报"一致"。现在逐个比对**产物里每个程序集**与线上文件的最后写入时间。
$mismatch = @()
foreach ($f in (Get-ChildItem -LiteralPath $stage.FullName -File | Where-Object { $_.Extension -in @('.dll', '.exe') })) {
    $target = Join-Path $InstallDir $f.Name
    if (-not (Test-Path -LiteralPath $target)) { $mismatch += ($f.Name + '(缺失)'); continue }
    $t = (Get-Item -LiteralPath $target).LastWriteTime
    if ($t -ne $f.LastWriteTime) { $mismatch += ("{0}(线上 {1} != 产物 {2})" -f $f.Name, $t, $f.LastWriteTime) }
}
if ($mismatch.Count -gt 0) {
    W ("!!! 部署未生效的程序集：" + ($mismatch -join '; '))
    W 'build-deploy-archive-agent-only-done'
    exit 5
}
W ("部署校验：产物中 {0} 个程序集与线上时间戳全部一致" -f (@(Get-ChildItem -LiteralPath $stage.FullName -File | Where-Object { $_.Extension -in @('.dll', '.exe') }).Count))

$cfg = Join-Path $InstallDir 'archiveagent.config.json'
if (Test-Path -LiteralPath $cfg) {
    $j = Get-Content -LiteralPath $cfg -Raw -Encoding UTF8 | ConvertFrom-Json
    $cur = @()
    if ($j.PSObject.Properties.Name -contains 'StorageRootFallbacks') { $cur = @($j.StorageRootFallbacks) }
    if ($cur -notcontains $FallbackRoot) {
        Copy-Item -LiteralPath $cfg -Destination "$cfg.bak-$(Get-Date -Format 'yyyyMMdd-HHmmss')" -Force
        if ($j.PSObject.Properties.Name -contains 'StorageRootFallbacks') { $j.StorageRootFallbacks = @($cur + $FallbackRoot) }
        else { $j | Add-Member -NotePropertyName StorageRootFallbacks -NotePropertyValue @($FallbackRoot) }
        $j | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $cfg -Encoding UTF8
        Restart-Service -Name $ServiceName -Force -ErrorAction SilentlyContinue
        Start-Sleep -Seconds 20
        W ("已在配置里补 StorageRootFallbacks={0}，并重启服务（状态 {1}）" -f $FallbackRoot, (Get-Service -Name $ServiceName).Status)
    } else {
        W ("StorageRootFallbacks 已包含 {0}，未改动" -f $FallbackRoot)
    }
}
W "build-deploy-archive-agent-only-done"
