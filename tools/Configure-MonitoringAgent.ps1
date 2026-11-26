<#
.SYNOPSIS
配置监控 Agent：显式开启核心采集模块（Fail-Closed 默认全关）+ 重启服务 + 回读中心三态。

.DESCRIPTION
现场问题：Agent.Modules 只显式列了 IisAppPools / UlsErrors，其余模块走 legacy 开关且都没有配置，
于是 Performance / WindowsEventLog / WindowsServices 的 effectiveEnabled 全是 false ——
「服务器性能」页永远没有采样、「错误中心」缺事件日志、关键服务状态缺失。
（IisTraffic 之所以有数据，是中心侧远程三态把它置于 Enabled。）

本脚本把 6 个监控模块都显式写入本地配置并 Enabled=true，保留已有的 AllowRemoteOverride。

.EXAMPLE
.\Configure-MonitoringAgent.ps1
#>
[CmdletBinding()]
param(
    [string]$ConfigPath = 'C:\SharePointMonitoring\Agent\appsettings.json',
    [string]$ServiceName = 'SharePointMonitoring.Agent',
    [string[]]$Modules = @('IisTraffic', 'UlsErrors', 'WindowsEventLog', 'Performance', 'IisAppPools', 'WindowsServices'),
    [int]$ServerNodeId = 22,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\configure-monitoring-agent.log'
)
$ErrorActionPreference = 'Stop'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}
trap { W ("!!! 异常终止: " + $_.Exception.Message); exit 1 }
Set-Content -LiteralPath $LogPath -Value ("# 配置监控 Agent " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8

if (-not (Test-Path -LiteralPath $ConfigPath)) { throw "配置文件不存在: $ConfigPath" }
$ts = Get-Date -Format 'yyyyMMdd-HHmmss'
Copy-Item -LiteralPath $ConfigPath -Destination "$ConfigPath.bak-$ts" -Force
W "已备份 -> $ConfigPath.bak-$ts"

function Set-Prop($obj, [string]$name, $value) {
    if ($obj.PSObject.Properties.Name -contains $name) { $obj.$name = $value }
    else { $obj | Add-Member -NotePropertyName $name -NotePropertyValue $value }
}

$json = Get-Content -LiteralPath $ConfigPath -Raw -Encoding UTF8 | ConvertFrom-Json
if (-not $json.Agent) { throw "配置缺少 Agent 节" }

$existing = @($json.Agent.Modules.PSObject.Properties.Name)
W ("修改前已显式配置模块: {0}" -f ($(if ($existing.Count) { $existing -join ',' } else { '（空）' })))

$map = @{}
foreach ($p in $json.Agent.Modules.PSObject.Properties) { $map[$p.Name] = $p.Value }
foreach ($m in $Modules) {
    if ($map.ContainsKey($m)) {
        $map[$m].Enabled = $true
        W ("  {0}: 置为 Enabled（保留 AllowRemoteOverride={1}）" -f $m, $map[$m].AllowRemoteOverride)
    } else {
        $map[$m] = [pscustomobject]@{ Enabled = $true; AllowRemoteOverride = $true }
        W ("  {0}: 新增 Enabled=true" -f $m)
    }
}
Set-Prop $json.Agent 'Modules' ([pscustomobject]$map)
$json | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $ConfigPath -Encoding UTF8
W "配置已写入"

W "重启服务 $ServiceName"
Restart-Service -Name $ServiceName -Force
Start-Sleep -Seconds 10
W ("服务状态：{0}" -f (Get-Service -Name $ServiceName).Status)

# 回读中心三态（等一轮心跳 + 远程配置拉取）
Start-Sleep -Seconds 30
try {
    $hdr = @{ 'X-User' = 'config-check'; 'X-Role' = 'SystemAdmin' }
    $r = Invoke-RestMethod -Uri ("http://127.0.0.1:5000/api/server-nodes/{0}/agent-modules" -f $ServerNodeId) -Headers $hdr -TimeoutSec 20
    W ("中心三态（期望版本 {0} / 已应用 {1}）：" -f $r.desiredConfigVersion, $r.appliedConfigVersion)
    foreach ($m in $r.items) {
        W ("  {0,-18} 本地={1,-6} 远程={2,-8} 生效={3,-6} 运行时={4,-10} 来源={5}" -f `
            $m.moduleKey, $m.localEnabled, $m.remoteOverrideMode, $m.effectiveEnabled, $m.runtimeState, $m.configSource)
    }
} catch { W ("回读中心失败: " + $_.Exception.Message) }
W "configure-monitoring-agent-done"
