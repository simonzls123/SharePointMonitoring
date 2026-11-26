<# 目标机上重启 DocPreview 服务并等 /health。 #>
[CmdletBinding()]
param(
    [string]$ServiceName = 'DocPreview',
    [int]$Port = 5188,
    [string]$LogFile = 'C:\SharePointMonitoring\tools\docpreview-restart.log'
)

$lines = New-Object System.Collections.Generic.List[string]
function Say([string]$text) { $lines.Add($text) | Out-Null; Write-Host $text }

Say "== 重启 $ServiceName $(Get-Date -Format 'HH:mm:ss') =="
Say ((& sc.exe stop $ServiceName 2>&1 | Out-String).Trim())
Start-Sleep -Seconds 4
Say ((& sc.exe start $ServiceName 2>&1 | Out-String).Trim())

$ok = $false
foreach ($i in 1..25) {
    Start-Sleep -Seconds 3
    try {
        $health = Invoke-RestMethod "http://127.0.0.1:$Port/health" -TimeoutSec 4
        Say ("conversion.enabled = " + $health.conversion.enabled)
        Say ($health | ConvertTo-Json -Depth 5 -Compress)
        $ok = $true
        break
    } catch { }
}
if (-not $ok) { Say '!! 未就绪' }
Say 'done'
$lines | Set-Content -LiteralPath $LogFile -Encoding UTF8
