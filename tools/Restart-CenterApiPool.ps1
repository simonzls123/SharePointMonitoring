<#
.SYNOPSIS
回收中心 API 应用池并等待 /health 恢复（存储设置等改动需重启 API 才生效）。
#>
[CmdletBinding()]
param(
    [string]$PoolName = 'MonitoringCenterPool',
    [string]$HealthUrl = 'http://127.0.0.1:5000/health',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\restart-center-pool.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# 回收中心应用池 " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8
try {
    Import-Module WebAdministration -ErrorAction Stop
    Restart-WebAppPool -Name $PoolName -ErrorAction Stop
    W ("已回收 " + $PoolName)
} catch { W ("回收失败: " + $_.Exception.Message); exit 1 }
for ($i = 0; $i -lt 30; $i++) {
    Start-Sleep -Seconds 5
    try {
        $r = Invoke-WebRequest $HealthUrl -UseBasicParsing -TimeoutSec 10
        if ($r.StatusCode -eq 200) { W ("健康检查 {0} -> {1} {2}（{3}s）" -f $HealthUrl, $r.StatusCode, $r.Content, ($i + 1) * 5); break }
    } catch { W ("  等待中…(" + $_.Exception.Message + ")") }
}
try {
    $s = $nav = Invoke-RestMethod 'http://127.0.0.1:5000/api/archive/storage-settings' -Headers @{ 'X-User' = 'pool-check'; 'X-Role' = 'SystemAdmin' } -TimeoutSec 20
    W ("生效的存储设置: backend={0} root={1}" -f $s.backend, $s.storageRoot)
} catch { W ("读取存储设置失败: " + $_.Exception.Message) }
W "restart-center-pool-done"
