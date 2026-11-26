$ErrorActionPreference = 'Continue'
$log = 'C:\SharePointMonitoring\tools\probe-appcmd-workers.log'
Set-Content -LiteralPath $log -Value ('# appcmd workers ' + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8
$appcmd = "$env:windir\system32\inetsrv\appcmd.exe"
Add-Content -LiteralPath $log -Value ("exists=" + (Test-Path $appcmd)) -Encoding UTF8
if (Test-Path $appcmd) {
    & $appcmd list wp 2>&1 | ForEach-Object { Add-Content -LiteralPath $log -Value $_ -Encoding UTF8 }
}
try {
    Add-Content -LiteralPath $log -Value 'APP_POOL_WAS Current Worker Process:' -Encoding UTF8
    (Get-Counter '\APP_POOL_WAS(*)\Current Worker Process' -ErrorAction Stop).CounterSamples |
        ForEach-Object { Add-Content -LiteralPath $log -Value ("{0}={1}" -f $_.InstanceName, $_.CookedValue) -Encoding UTF8 }
} catch {
    Add-Content -LiteralPath $log -Value ('APP_POOL_WAS probe failed: ' + $_.Exception.Message) -Encoding UTF8
}
Add-Content -LiteralPath $log -Value 'probe-appcmd-workers-done' -Encoding UTF8
