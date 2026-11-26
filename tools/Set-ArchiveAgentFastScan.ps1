<#
.SYNOPSIS
调整归档 Agent 的 FastScan 参数（当前支持：近 N 天修改保护 RecentModifyGuardDays）。

.DESCRIPTION
`RecentModifyGuardDays` 默认 7：刚改过的文件不归档（防止"用户还在编辑就被搬走"）。
做归档全链路演练/试点目录时常常需要临时设 0（立即归档），本脚本负责改配置 + 重启 + 回读日志。

.EXAMPLE
.\Set-ArchiveAgentFastScan.ps1 -RecentModifyGuardDays 0
#>
[CmdletBinding()]
param(
    [string]$ConfigPath = 'C:\SharePointMonitoring\ArchiveAgent\archiveagent.config.json',
    [string]$ServiceName = 'SharePointArchiveAgent',
    [int]$RecentModifyGuardDays = -1,
    [int]$IntervalSeconds = -1,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\set-archiveagent-fastscan.log'
)
$ErrorActionPreference = 'Stop'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}
trap { W ("!!! 异常: " + $_.Exception.Message); exit 1 }
Set-Content -LiteralPath $LogPath -Value ("# 调整 FastScan " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8

function Set-Prop($obj, [string]$name, $value) {
    if ($obj.PSObject.Properties.Name -contains $name) { $obj.$name = $value }
    else { $obj | Add-Member -NotePropertyName $name -NotePropertyValue $value }
}

$ts = Get-Date -Format 'yyyyMMdd-HHmmss'
Copy-Item -LiteralPath $ConfigPath -Destination "$ConfigPath.bak-$ts" -Force
W "已备份 -> $ConfigPath.bak-$ts"

$json = Get-Content -LiteralPath $ConfigPath -Raw -Encoding UTF8 | ConvertFrom-Json
if (-not ($json.PSObject.Properties.Name -contains 'FastScan')) { Set-Prop $json 'FastScan' ([pscustomobject]@{}) }

if ($RecentModifyGuardDays -ge 0) {
    Set-Prop $json.FastScan 'RecentModifyGuardDays' $RecentModifyGuardDays
    W ("FastScan.RecentModifyGuardDays = {0}" -f $RecentModifyGuardDays)
}
if ($IntervalSeconds -gt 0) {
    Set-Prop $json.FastScan 'IntervalSeconds' $IntervalSeconds
    W ("FastScan.IntervalSeconds = {0}" -f $IntervalSeconds)
}
Set-Prop $json.FastScan 'Enabled' $true
$json | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $ConfigPath -Encoding UTF8

Restart-Service -Name $ServiceName -Force
Start-Sleep -Seconds 10
W ("服务状态：{0}" -f (Get-Service -Name $ServiceName).Status)
Start-Sleep -Seconds 75
$log = 'C:\SharePointMonitoring\ArchiveAgent\logs\archive-agent.log'
if (Test-Path -LiteralPath $log) {
    W "--- 日志尾部 ---"
    foreach ($l in (Get-Content -LiteralPath $log -Tail 6 -Encoding UTF8)) { W ("    " + $l) }
}
W 'set-archiveagent-fastscan-done'
