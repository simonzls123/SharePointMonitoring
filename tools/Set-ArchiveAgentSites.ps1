<#
.SYNOPSIS
设置归档 Agent 负责的网站集（一机一 Agent 可绑多网站集）并重启服务，然后回读中心登记结果。

.DESCRIPTION
对应 PRD v3 R6：Agent 按 SiteUrls 领取任务（claim 按 site_url 过滤），
中心侧 `archive_agent_site` 由 Agent 心跳登记，可用于核对"这台机到底负责哪些站点集"。

.EXAMPLE
.\Set-ArchiveAgentSites.ps1 -SiteUrls 'http://win-0hcos5to4j1/sites/ArchTest01','http://win-0hcos5to4j1/sites/ArchTest02'
#>
[CmdletBinding()]
param(
    [string]$ConfigPath = 'C:\SharePointMonitoring\ArchiveAgent\archiveagent.config.json',
    [string]$ServiceName = 'SharePointArchiveAgent',
    [Parameter(Mandatory = $true)][string[]]$SiteUrls,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\set-archiveagent-sites.log'
)
$ErrorActionPreference = 'Stop'
function W([string]$m) {
    Write-Host $m
    try { Add-Content -LiteralPath $LogPath -Value ("[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m) -Encoding UTF8 } catch { }
}
trap { W ("!!! 异常: " + $_.Exception.Message); exit 1 }
Set-Content -LiteralPath $LogPath -Value ("# 设置归档 Agent 站点集 " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8

function Set-Prop($obj, [string]$name, $value) {
    if ($obj.PSObject.Properties.Name -contains $name) { $obj.$name = $value }
    else { $obj | Add-Member -NotePropertyName $name -NotePropertyValue $value }
}

$ts = Get-Date -Format 'yyyyMMdd-HHmmss'
Copy-Item -LiteralPath $ConfigPath -Destination "$ConfigPath.bak-$ts" -Force
W "已备份 -> $ConfigPath.bak-$ts"

# 传参兜底：PowerShell 里 `-SiteUrls a,b` 会绑定成**一个**含逗号的字符串，
# 写进配置后 Agent 会把 "a,b" 当成一个网站集 → 中心查不到策略 → FastScan 永远"站点=0 行=0"，
# 归档静默停摆（2026-09-22 现场就是这么踩的）。这里先拆开再写。
$normalized = @(
    foreach ($u in $SiteUrls) {
        foreach ($piece in ([string]$u -split '[,;]')) {
            $v = $piece.Trim()
            if ($v) { $v.TrimEnd('/') }
        }
    }
) | Select-Object -Unique
if ($normalized.Count -eq 0) { throw 'SiteUrls 为空' }
foreach ($u in $normalized) {
    if ($u -notmatch '^https?://') { throw "网站集地址不合法（必须 http/https 开头）：$u" }
}
$SiteUrls = $normalized

$json = Get-Content -LiteralPath $ConfigPath -Raw -Encoding UTF8 | ConvertFrom-Json
$old = @($json.SiteUrls)
W ("原 SiteUrls：{0}" -f ($old -join ', '))
Set-Prop $json 'SiteUrls' $SiteUrls
Set-Prop $json 'SiteUrl' $SiteUrls[0]     # 兼容旧字段
$json | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $ConfigPath -Encoding UTF8
W ("新 SiteUrls：{0}" -f ($SiteUrls -join ', '))

Restart-Service -Name $ServiceName -Force
Start-Sleep -Seconds 12
W ("服务状态：{0}" -f (Get-Service -Name $ServiceName).Status)
Start-Sleep -Seconds 75

$log = 'C:\SharePointMonitoring\ArchiveAgent\logs\archive-agent.log'
if (Test-Path -LiteralPath $log) {
    W "--- 日志尾部（应出现 站点=N 的 FastScan）---"
    foreach ($l in (Get-Content -LiteralPath $log -Tail 8 -Encoding UTF8)) { W ("    " + $l) }
}
try {
    $m = Invoke-RestMethod -Uri 'http://127.0.0.1:5000/api/archive/agents/monitor' -Headers @{ 'X-User' = 'sites-check'; 'X-Role' = 'SystemAdmin' } -TimeoutSec 20
    foreach ($a in $m.agents) { W ("中心登记：{0} 状态={1} 站点数={2} -> {3}" -f $a.agentId, $a.status, @($a.sites).Count, (@($a.sites) -join ', ')) }
} catch { W ("回读中心失败: " + $_.Exception.Message) }
W "set-archiveagent-sites-done"
