<#
.SYNOPSIS
在归档 Agent 上开启 SharePoint 审计采集（SPAuditQuery → 中心 sp_audit）。

.DESCRIPTION
现场问题：ArchiveAgentOptions.EnableAuditCollection 默认 false、AuditSiteUrls 默认空，
于是「用户操作审计」页永远显示"需在站点集开启审计并由 Archive.Agent 采集"。
前置：站点集审计必须已开（tools\Enable-SiteAudit.ps1）。

本脚本：备份配置 → 打开 EnableAuditCollection + 写入 AuditSiteUrls → 重启服务 → 回读中心审计行数。

.EXAMPLE
.\Configure-ArchiveAgentAudit.ps1
#>
[CmdletBinding()]
param(
    [string]$ConfigPath = 'C:\SharePointMonitoring\ArchiveAgent\archiveagent.config.json',
    [string]$ServiceName = 'SharePointArchiveAgent',
    [string[]]$AuditSiteUrls = @('http://win-0hcos5to4j1/sites/ArchTest01'),
    [int]$AuditIntervalSeconds = 60,
    [int]$AuditLookbackMinutes = 10,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\configure-archive-audit.log'
)
$ErrorActionPreference = 'Stop'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}
trap { W ("!!! 异常: " + $_.Exception.Message); exit 1 }
Set-Content -LiteralPath $LogPath -Value ("# 归档 Agent 审计采集 " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8

function Set-Prop($obj, [string]$name, $value) {
    if ($obj.PSObject.Properties.Name -contains $name) { $obj.$name = $value }
    else { $obj | Add-Member -NotePropertyName $name -NotePropertyValue $value }
}

$ts = Get-Date -Format 'yyyyMMdd-HHmmss'
Copy-Item -LiteralPath $ConfigPath -Destination "$ConfigPath.bak-$ts" -Force
W "已备份 -> $ConfigPath.bak-$ts"

$json = Get-Content -LiteralPath $ConfigPath -Raw -Encoding UTF8 | ConvertFrom-Json
Set-Prop $json 'EnableAuditCollection' $true
Set-Prop $json 'AuditSiteUrls' $AuditSiteUrls
Set-Prop $json 'AuditIntervalSeconds' $AuditIntervalSeconds
Set-Prop $json 'AuditLookbackMinutes' $AuditLookbackMinutes
if (-not ($json.PSObject.Properties.Name -contains 'AuditMaxRowsPerSite')) { Set-Prop $json 'AuditMaxRowsPerSite' 2000 }
$json | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $ConfigPath -Encoding UTF8
W ("已开启审计采集：站点 {0}，间隔 {1}s，回看 {2} 分钟" -f ($AuditSiteUrls -join ','), $AuditIntervalSeconds, $AuditLookbackMinutes)

Restart-Service -Name $ServiceName -Force
Start-Sleep -Seconds 10
W ("服务状态：{0}" -f (Get-Service -Name $ServiceName).Status)
Start-Sleep -Seconds 60

$log = 'C:\SharePointMonitoring\ArchiveAgent\logs\archive-agent.log'
if (Test-Path -LiteralPath $log) {
    W "--- 日志尾部 ---"
    foreach ($l in (Get-Content -LiteralPath $log -Tail 10 -Encoding UTF8)) { W ("    " + $l) }
}
try {
    $r = Invoke-RestMethod -Uri 'http://127.0.0.1:5000/api/sp-audit?page=1&pageSize=1' -Headers @{ 'X-User' = 'audit-check'; 'X-Role' = 'SystemAdmin' } -TimeoutSec 20
    W ("中心审计行数：{0}" -f $r.total)
} catch { W ("回读 /api/sp-audit 失败: " + $_.Exception.Message) }
W "configure-archive-audit-done"
