$ErrorActionPreference = 'Continue'
$log = 'C:\SharePointMonitoring\tools\start-center-pool.log'
Set-Content -LiteralPath $log -Value ('# start center pool ' + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8
function W([string]$m) { Write-Host $m; Add-Content -LiteralPath $log -Value $m -Encoding UTF8 }
try {
    Import-Module WebAdministration -ErrorAction Stop
    W ('before=' + (Get-WebAppPoolState -Name 'MonitoringCenterPool').Value)
    Stop-WebAppPool -Name 'MonitoringCenterPool' -ErrorAction SilentlyContinue
    Start-Sleep -Seconds 3
    Start-WebAppPool -Name 'MonitoringCenterPool' -ErrorAction Stop
    Start-Sleep -Seconds 8
    W ('after=' + (Get-WebAppPoolState -Name 'MonitoringCenterPool').Value)
} catch {
    W ('pool start failed: ' + $_.Exception.Message)
}
try {
    $r = Invoke-WebRequest -Uri 'http://127.0.0.1:5000/health' -UseBasicParsing -TimeoutSec 20
    W ('health=' + [int]$r.StatusCode + ' ' + $r.Content)
} catch {
    W ('health failed: ' + $_.Exception.Message)
}
W 'start-center-pool-done'
