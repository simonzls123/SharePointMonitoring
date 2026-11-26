<#
.SYNOPSIS
把新发放的专属 Token 落到归档 Agent 配置并重启服务（替换演示 Token）。

.DESCRIPTION
现场归档 Agent 一直在用 demo-agent-token（Agent 日志自己告警）。本脚本：
  读 token（-Token 或 tools\agent-token.txt）→ 备份配置 → 写入 archiveagent.config.json
  → 重启服务 → 回读日志与中心在线状态 → 删除明文 token 文件。

.EXAMPLE
.\Set-ArchiveAgentToken.ps1
#>
[CmdletBinding()]
param(
    [string]$ConfigPath = 'C:\SharePointMonitoring\ArchiveAgent\archiveagent.config.json',
    [string]$ConfigDir = 'C:\SharePointMonitoring\ArchiveAgent',
    [string]$ServiceName = 'SharePointArchiveAgent',
    [string]$Token = '',
    [string]$TokenFile = 'C:\SharePointMonitoring\tools\agent-token.txt',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\set-archive-agent-token.log'
)
$ErrorActionPreference = 'Stop'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}
trap { W ("!!! 异常: " + $_.Exception.Message); exit 1 }
Set-Content -LiteralPath $LogPath -Value ("# 设置归档 Agent Token " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8

if ([string]::IsNullOrWhiteSpace($Token)) {
    if (-not (Test-Path -LiteralPath $TokenFile)) { throw "既没有 -Token，也找不到 $TokenFile" }
    $Token = ((Get-Content -LiteralPath $TokenFile -Encoding UTF8) | Where-Object { $_ -match '^token=' }) -replace '^token=', ''
    $Token = $Token.Trim()
}
if ($Token.Length -lt 32) { throw "Token 长度异常：$($Token.Length)" }
W ("使用 Token（前 8 位）: " + $Token.Substring(0, 8) + "…（长度 $($Token.Length)）")

$ts = Get-Date -Format 'yyyyMMdd-HHmmss'
Copy-Item -LiteralPath $ConfigPath -Destination "$ConfigPath.bak-$ts" -Force
W "已备份 -> $ConfigPath.bak-$ts"

$json = Get-Content -LiteralPath $ConfigPath -Raw -Encoding UTF8 | ConvertFrom-Json
if ($json.PSObject.Properties.Name -contains 'Token') { $json.Token = $Token }
else { $json | Add-Member -NotePropertyName Token -NotePropertyValue $Token }
$json | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $ConfigPath -Encoding UTF8
W ("配置已更新：AgentId={0} 中心={1}" -f $json.AgentId, $json.CenterBaseUrl)

Restart-Service -Name $ServiceName -Force
Start-Sleep -Seconds 10
W ("服务状态：{0}" -f (Get-Service -Name $ServiceName).Status)
Start-Sleep -Seconds 30

$log = Join-Path $ConfigDir 'logs\archive-agent.log'
if (Test-Path -LiteralPath $log) {
    W "--- 重启后日志 ---"
    foreach ($l in (Get-Content -LiteralPath $log -Tail 12 -Encoding UTF8)) { W ("    " + $l) }
}
try {
    $m = Invoke-RestMethod -Uri 'http://127.0.0.1:5000/api/archive/agents/monitor' -Headers @{ 'X-User' = 'token-check'; 'X-Role' = 'SystemAdmin' } -TimeoutSec 20
    foreach ($a in $m.agents) { W ("中心：{0} 状态={1} alive={2} 心跳龄={3}s" -f $a.agentId, $a.status, $a.alive, $a.heartbeatAgeSeconds) }
} catch { W ("查中心失败: " + $_.Exception.Message) }

if (Test-Path -LiteralPath $TokenFile) { Remove-Item -LiteralPath $TokenFile -Force; W "已删除明文 token 文件 $TokenFile" }
W "set-archive-agent-token-done"
