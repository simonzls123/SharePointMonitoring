<#
.SYNOPSIS
临时把归档 Agent 的 CenterBaseUrl 指向别处（用于演练/回归）并重启服务，回读确认。

.EXAMPLE
.\Set-AgentCenterUrl.ps1 -CenterBaseUrl http://127.0.0.1:5099   # 指向"挂起服务器"制造超时
.\Set-AgentCenterUrl.ps1 -CenterBaseUrl http://127.0.0.1:5000   # 恢复正常
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$CenterBaseUrl,
    [string]$AgentDir = 'C:\SharePointMonitoring\ArchiveAgent',
    [string]$ServiceName = 'SharePointArchiveAgent',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\set-agent-center-url.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value ("[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m) -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# set agent center url " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8
$changed = @()
foreach ($f in (Get-ChildItem -LiteralPath $AgentDir -Filter '*.config.json' -File -ErrorAction SilentlyContinue)) {
    $json = Get-Content -LiteralPath $f.FullName -Raw -Encoding UTF8 | ConvertFrom-Json
    $old = $json.CenterBaseUrl
    Copy-Item -LiteralPath $f.FullName -Destination ($f.FullName + '.bak-centerurl-' + (Get-Date -Format 'yyyyMMddHHmmss')) -Force
    $json | Add-Member -NotePropertyName CenterBaseUrl -NotePropertyValue $CenterBaseUrl -Force
    $json | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $f.FullName -Encoding UTF8
    W ('{0}: CenterBaseUrl {1} → {2}' -f $f.Name, $old, (Get-Content -LiteralPath $f.FullName -Raw -Encoding UTF8 | ConvertFrom-Json).CenterBaseUrl)
    $changed += $f.FullName
}
if ($changed.Count -eq 0) { W '未找到配置'; W 'set-agent-center-url-done'; return }
try { Restart-Service -Name $ServiceName -Force -ErrorAction Stop; Start-Sleep -Seconds 6; W ('  状态=' + (Get-Service -Name $ServiceName).Status) }
catch { W ('  重启失败：' + $_.Exception.Message) }
W 'set-agent-center-url-done'
