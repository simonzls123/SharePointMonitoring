$log = 'C:\SharePointMonitoring\tools\diag-api-startup.log'
Set-Content -LiteralPath $log -Value ('# api startup errors ' + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8
function W([string]$m) { Write-Host $m; Add-Content -LiteralPath $log -Value $m -Encoding UTF8 }
try {
    Get-WinEvent -FilterHashtable @{ LogName = 'Application'; StartTime = (Get-Date).AddMinutes(-15); Level = 1,2,3 } -MaxEvents 100 -ErrorAction Stop |
        Where-Object { $_.ProviderName -match 'AspNetCore|IIS|\.NET Runtime|Application Error|Windows Error Reporting' -or $_.Message -match 'Monitoring.Api|500.30' } |
        Select-Object -First 20 |
        ForEach-Object { W ('[' + $_.TimeCreated.ToString('HH:mm:ss') + '] ' + $_.ProviderName + ' / ' + $_.Id); W $_.Message }
} catch { W ('event read failed: ' + $_.Exception.Message) }
W 'diag-api-startup-done'
