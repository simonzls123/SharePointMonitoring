<#
.SYNOPSIS
核对监控 Agent 各采集模块的真实运行状态（专抓"配置说开着、实际不出数据"）。

.DESCRIPTION
背景：采集模块总检发现 `event_log_raw` 一条数据都没有，而 Agent 配置里 WindowsEventLog=Enabled。
本脚本取三类证据：
  1) Agent 自己写进 Windows 事件日志的消息（含模块启停/失败）；
  2) 模块状态文件（remote-config.json / 模块监督状态，如存在）；
  3) 各采集游标文件的新鲜度（cursors/evtcursors/ulscursors）——游标在动说明采集在跑。
#>
[CmdletBinding()]
param(
    [string]$Provider = 'SharePointMonitoring.Agent',
    [int]$Hours = 3,
    [string]$StateDir = 'C:\ProgramData\SharePointMonitoring\Agent\state',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\diag-agent-module-state.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# 采集模块状态核对 " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8

W ("== 1. Agent 事件日志（最近 {0} 小时，provider={1}）==" -f $Hours, $Provider)
try {
    $ev = Get-WinEvent -FilterHashtable @{ LogName = 'Application'; ProviderName = $Provider; StartTime = (Get-Date).AddHours(-$Hours) } -MaxEvents 300 -ErrorAction SilentlyContinue
    W ("  共 {0} 条" -f @($ev).Count)
    $ev | Group-Object { (($_.Message -split "`r?`n") | Where-Object { $_.Trim() } | Select-Object -Skip 2 -First 1) } |
        Sort-Object Count -Descending | Select-Object -First 12 |
        ForEach-Object { W ("  x{0,4}  {1}" -f $_.Count, $_.Name) }
} catch { W ("  读取失败: " + $_.Exception.Message) }

W ""
W "== 2. 模块相关关键字（EventLog/模块/WindowsEventLog）=="
try {
    Get-WinEvent -FilterHashtable @{ LogName = 'Application'; ProviderName = $Provider; StartTime = (Get-Date).AddHours(-$Hours) } -MaxEvents 500 -ErrorAction SilentlyContinue |
        Where-Object { $_.Message -match 'EventLog|WindowsEventLog|模块|Module' } |
        Select-Object -First 15 |
        ForEach-Object { W ("  [{0:HH:mm:ss}] {1}" -f $_.TimeCreated, (($_.Message -split "`r?`n") | Where-Object { $_.Trim() } | Select-Object -Skip 2 -First 2) -join ' / ') }
} catch { W ("  读取失败: " + $_.Exception.Message) }

W ""
W "== 3. 状态/游标文件新鲜度 =="
if (Test-Path -LiteralPath $StateDir) {
    Get-ChildItem -LiteralPath $StateDir -File | Sort-Object LastWriteTime -Descending | ForEach-Object {
        W ("  {0,-22} 最后写入 {1:HH:mm:ss}  大小 {2} 字节" -f $_.Name, $_.LastWriteTime, $_.Length)
    }
    $evtCursor = Join-Path $StateDir 'evtcursors.json'
    if (Test-Path -LiteralPath $evtCursor) {
        W "  --- evtcursors.json 内容"
        Get-Content -LiteralPath $evtCursor -Raw -Encoding UTF8 | ForEach-Object { W ("  " + $_) }
    }
} else { W ("  找不到 " + $StateDir) }

W ""
W "== 4. 模块开关清单（appsettings + 远程覆盖）=="
$cfg = 'C:\SharePointMonitoring\Agent\appsettings.json'
if (Test-Path -LiteralPath $cfg) {
    $j = Get-Content -LiteralPath $cfg -Raw -Encoding UTF8 | ConvertFrom-Json
    foreach ($p in $j.Agent.Modules.PSObject.Properties) { W ("  {0}: Enabled={1} AllowRemoteOverride={2}" -f $p.Name, $p.Value.Enabled, $p.Value.AllowRemoteOverride) }
}
$rc = Join-Path $StateDir 'remote-config.json'
if (Test-Path -LiteralPath $rc) { W ("  remote-config: " + (Get-Content -LiteralPath $rc -Raw -Encoding UTF8)) }
W "diag-agent-module-state-done"
