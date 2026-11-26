<#
.SYNOPSIS
回收独立预览服务的应用池（用于冷启动测量 / 发布后预热）。
#>
[CmdletBinding()]
param(
    [string]$AppPool = 'DocPreviewPool',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\restart-preview-pool.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    Write-Host $m
    try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { }
}
Set-Content -LiteralPath $LogPath -Value ("# restart preview pool " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8
W "回收应用池 $AppPool"
& "$env:SystemRoot\system32\inetsrv\appcmd.exe" recycle apppool /apppool.name:$AppPool 2>&1 | ForEach-Object { W ("  " + $_) }
Start-Sleep -Seconds 3
try {
    $r = Invoke-WebRequest -Uri 'http://127.0.0.1:8080/health' -TimeoutSec 20 -UseBasicParsing -ErrorAction Stop
    W ("  /health " + $r.StatusCode)
} catch { W ("  /health 失败：" + $_.Exception.Message) }
W 'restart-preview-pool-done'
