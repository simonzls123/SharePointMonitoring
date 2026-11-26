<#
.SYNOPSIS
查当前农场的 WOPI 绑定与 WOPI 区（决定"浏览器里打开"这条路通不通）。
.NOTES
2026-09-21：用于评估"拦 WopiFrame 页面 → 跳我们的预览"这条方案的前提条件。
#>
[CmdletBinding()]
param([string]$LogPath = 'C:\SharePointMonitoring\tools\wopi-binding.log')
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}
try {
    try { Add-PSSnapin Microsoft.SharePoint.PowerShell -ErrorAction Stop } catch { W ('snapin: ' + $_.Exception.Message) }
    $b = @(Get-SPWOPIBinding)
    W ("WOPI 绑定数量 = " + $b.Count)
    $b | Select-Object -First 12 | ForEach-Object { W ("  " + $_.Action + " | " + $_.Extension + " | " + $_.ProgId + " | " + $_.ServerName) }
    $z = Get-SPWOPIZone
    W ("WOPI 区 = " + $z)
    $apps = @(Get-SPWOPISuppressionSetting -ErrorAction SilentlyContinue)
    W ("WOPI 抑制设置数量 = " + $apps.Count)
} catch { W ('异常: ' + $_.Exception.Message) }
W 'wopi-binding-done'
