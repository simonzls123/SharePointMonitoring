<#
.SYNOPSIS
设置归档 Agent 的带宽限速（MaxBytesPerSecond，0=不限速）并重启服务，回读确认。

.DESCRIPTION
生产上需要在业务高峰"限速归档"，避免把存储/网络打满。本脚本改 Agent 配置里的
`MaxBytesPerSecond`（字节/秒），重启 `SharePointArchiveAgent`，并打印回读值。

.EXAMPLE
.\Set-AgentThrottle.ps1 -BytesPerSecond 10485760   # 10 MB/s
.\Set-AgentThrottle.ps1 -BytesPerSecond 0          # 取消限速
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][int]$BytesPerSecond,
    [string]$AgentDir = 'C:\SharePointMonitoring\ArchiveAgent',
    [string]$ServiceName = 'SharePointArchiveAgent',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\set-agent-throttle.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    Write-Host $m
    try { Add-Content -LiteralPath $LogPath -Value ("[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m) -Encoding UTF8 } catch { }
}
try { Set-Content -LiteralPath $LogPath -Value ("# set agent throttle " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8 } catch { }

$changed = @()
foreach ($f in (Get-ChildItem -LiteralPath $AgentDir -Filter '*.config.json' -File -ErrorAction SilentlyContinue)) {
    $json = Get-Content -LiteralPath $f.FullName -Raw -Encoding UTF8 | ConvertFrom-Json
    $old = if ($json.PSObject.Properties.Name -contains 'MaxBytesPerSecond') { $json.MaxBytesPerSecond } else { '<缺>' }
    Copy-Item -LiteralPath $f.FullName -Destination ($f.FullName + '.bak-throttle-' + (Get-Date -Format 'yyyyMMddHHmmss')) -Force
    $json | Add-Member -NotePropertyName MaxBytesPerSecond -NotePropertyValue $BytesPerSecond -Force
    $json | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $f.FullName -Encoding UTF8
    $back = Get-Content -LiteralPath $f.FullName -Raw -Encoding UTF8 | ConvertFrom-Json
    W ('{0}：MaxBytesPerSecond {1} → {2}（回读 {2}）' -f $f.Name, $old, $back.MaxBytesPerSecond)
    $changed += $f.FullName
}
if ($changed.Count -eq 0) { W '未找到 Agent 配置'; W 'set-agent-throttle-done'; return }

W ('重启服务 ' + $ServiceName)
try { Restart-Service -Name $ServiceName -Force -ErrorAction Stop; Start-Sleep -Seconds 6; W ('  状态=' + (Get-Service -Name $ServiceName).Status) }
catch { W ('  重启失败：' + $_.Exception.Message) }
W ('限速生效值 = ' + $BytesPerSecond + ' 字节/秒' + $(if ($BytesPerSecond -eq 0) { '（不限速）' } else { '' }))
W 'set-agent-throttle-done'
