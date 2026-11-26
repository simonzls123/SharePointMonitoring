<#
.SYNOPSIS
归档 Agent（net472 服务）就地升级：替换 exe/dll、保留现场配置、重启服务、回读日志与中心状态。

.DESCRIPTION
顺序：停服务 → 整目录备份 ArchiveAgent.bak-<时间戳> → 保存 archiveagent.config.json
→ 拷贝新发布文件（exe/dll/pdb + 依赖）→ 还原现场配置 → 起服务 → 观察日志与中心心跳。

.EXAMPLE
.\Deploy-ArchiveAgent.ps1 -StageDir C:\SharePointMonitoring\stage-archive-agent-20260922
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$StageDir,
    [string]$InstallDir = 'C:\SharePointMonitoring\ArchiveAgent',
    [string]$ServiceName = 'SharePointArchiveAgent',
    [int]$ObserveSeconds = 90,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\deploy-archive-agent.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}
Set-Content -LiteralPath $LogPath -Value ("# 部署归档 Agent " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8

if (-not (Test-Path -LiteralPath (Join-Path $StageDir 'Archive.Agent.exe'))) { throw "发布目录缺少 Archive.Agent.exe: $StageDir" }
$ts = Get-Date -Format 'yyyyMMdd-HHmmss'
$backup = "$InstallDir.bak-$ts"

W "停止服务 $ServiceName"
Stop-Service -Name $ServiceName -Force -ErrorAction SilentlyContinue
for ($i = 0; $i -lt 30; $i++) {
    $s = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
    if (-not $s -or $s.Status -eq 'Stopped') { break }
    Start-Sleep -Seconds 1
}
W ("服务状态：{0}" -f ((Get-Service -Name $ServiceName -ErrorAction SilentlyContinue).Status))

Copy-Item -LiteralPath $InstallDir -Destination $backup -Recurse -Force
W "已备份 -> $backup"

$cfgKeep = Join-Path $env:TEMP ("archiveagent-" + $ts + ".config.json")
Copy-Item -LiteralPath (Join-Path $InstallDir 'archiveagent.config.json') -Destination $cfgKeep -Force
W "已保存现场配置"

& robocopy $StageDir $InstallDir /E /XF archiveagent.config.json /NFL /NDL /NJH /NJS /NP | Out-Null
W ("robocopy 退出码 {0}（0-7 为成功）" -f $LASTEXITCODE)
Copy-Item -LiteralPath $cfgKeep -Destination (Join-Path $InstallDir 'archiveagent.config.json') -Force
W "已还原现场配置"

Start-Service -Name $ServiceName -ErrorAction SilentlyContinue
Start-Sleep -Seconds 8
W ("服务状态：{0}" -f ((Get-Service -Name $ServiceName -ErrorAction SilentlyContinue).Status))

W ("观察 {0} 秒" -f $ObserveSeconds)
Start-Sleep -Seconds $ObserveSeconds
$log = Join-Path $InstallDir 'logs\archive-agent.log'
if (Test-Path -LiteralPath $log) {
    W "--- 日志尾部 ---"
    foreach ($l in (Get-Content -LiteralPath $log -Tail 14 -Encoding UTF8)) { W ("    " + $l) }
}
try {
    $m = Invoke-RestMethod -Uri 'http://127.0.0.1:5000/api/archive/agents/monitor' -Headers @{ 'X-User' = 'deploy-check'; 'X-Role' = 'SystemAdmin' } -TimeoutSec 20
    foreach ($a in $m.agents) { W ("中心：{0} 状态={1} alive={2} 心跳龄={3}s 版本={4}" -f $a.agentId, $a.status, $a.alive, $a.heartbeatAgeSeconds, $a.version) }
    $au = Invoke-RestMethod -Uri 'http://127.0.0.1:5000/api/sp-audit?page=1&pageSize=1' -Headers @{ 'X-User' = 'deploy-check'; 'X-Role' = 'SystemAdmin' } -TimeoutSec 20
    W ("中心审计行数：{0}" -f $au.total)
} catch { W ("回读失败: " + $_.Exception.Message) }
W "回滚方式：停服务 → Remove-Item $InstallDir -Recurse -Force → Move-Item $backup $InstallDir → 起服务"
W "deploy-archive-agent-done"
