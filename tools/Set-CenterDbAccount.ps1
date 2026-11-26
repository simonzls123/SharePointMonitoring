<#
.SYNOPSIS
把中心（Api + Worker）的监控库连接从 sa 切到最小权限账号（PRD v3 R11/A21），可回滚。

.DESCRIPTION
改写两个 appsettings.json 的 Monitoring:ConnectionString（保留其余配置），重启服务并自检：
  /health、/api/archive/policies、写路径（audit 落库）。
口令经参数传入（计划任务方式投送时参数为字符串），只写进服务器本地配置文件，不落仓库。

.EXAMPLE
.\Set-CenterDbAccount.ps1 -Login archive_center -Password <pwd>
.\Set-CenterDbAccount.ps1 -Login sa -Password <pwd>     # 回滚
#>
[CmdletBinding()]
param(
    [string]$ApiDir = 'C:\SharePointMonitoring\Api',
    [string]$WorkerDir = 'C:\SharePointMonitoring\Worker',
    [string]$Login = 'archive_center',
    [Parameter(Mandatory = $true)][string]$Password,
    [string]$Server = '192.0.2.6',
    [string]$Database = 'SharePointMonitoring',
    [string]$ApiService = 'SharePointMonitoring.Api',
    [string]$WorkerService = 'SharePointMonitoring.Worker',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\set-centerdb.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}

$cs = "Server=$Server;Database=$Database;User Id=$Login;Password=$Password;TrustServerCertificate=True;Encrypt=True"
foreach ($dir in @($ApiDir, $WorkerDir)) {
    $f = Join-Path $dir 'appsettings.json'
    if (-not (Test-Path -LiteralPath $f)) { W "跳过（不存在）：$f"; continue }
    Copy-Item -LiteralPath $f -Destination ($f + '.before-centerdb-switch') -Force
    $json = Get-Content -LiteralPath $f -Raw -Encoding UTF8 | ConvertFrom-Json
    if (-not $json.Monitoring) { W "$f 没有 Monitoring 节"; continue }
    $json.Monitoring.ConnectionString = $cs
    ($json | ConvertTo-Json -Depth 8) | Set-Content -LiteralPath $f -Encoding UTF8
    W ("{0}：连接串已改为 User Id={1}（备份 .before-centerdb-switch）" -f $f, $Login)
}

foreach ($svc in @($ApiService, $WorkerService)) {
    Restart-Service -Name $svc -Force -ErrorAction Continue
    Start-Sleep -Seconds 2
    W ("{0} = {1}" -f $svc, (Get-Service $svc -ErrorAction SilentlyContinue).Status)
}
Start-Sleep -Seconds 12

function Probe([string]$url) {
    try { $r = Invoke-WebRequest -Uri $url -UseBasicParsing -TimeoutSec 20; return ("{0} {1}" -f [int]$r.StatusCode, ([string]$r.Content).Substring(0, [Math]::Min(120, ([string]$r.Content).Length))) }
    catch { return "FAIL " + $_.Exception.Message }
}
W ("health   = " + (Probe 'http://127.0.0.1:5000/health'))
W ("policies = " + (Probe 'http://127.0.0.1:5000/api/archive/policies'))
W ("agents   = " + (Probe 'http://127.0.0.1:5000/api/archive/agents/monitor'))

# 写路径自检：写一条打开审计，再读回来（证明 db_datawriter 生效）
try {
    $h = @{ 'X-Agent-Token' = 'demo-agent-token'; 'Content-Type' = 'application/json' }
    $body = '{"archiveId":"ARC-CENTERDB-SELFTEST","method":"PUT","url":"/sites/self-test.bin","actor":"self-test"}'
    $w = Invoke-WebRequest -Uri 'http://127.0.0.1:5000/api/archive/agent/online-open/denied' -Method Post -Headers $h -Body $body -UseBasicParsing -TimeoutSec 20
    W ("写路径（回写审计）= {0}" -f [int]$w.StatusCode)
    $r = Invoke-WebRequest -Uri 'http://127.0.0.1:5000/api/archive/open-audit?archiveId=ARC-CENTERDB-SELFTEST' -UseBasicParsing -TimeoutSec 20
    W ("读回审计 = {0}" -f ([string]$r.Content).Substring(0, [Math]::Min(160, ([string]$r.Content).Length)))
} catch { W ("写路径自检失败：" + $_.Exception.Message) }
W "set-centerdb-done"
