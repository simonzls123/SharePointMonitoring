<# Isolated lifecycle drill. Only processes created by this script are terminated. #>
[CmdletBinding()]
param([Parameter(Mandatory)][string]$PackageRoot,[Parameter(Mandatory)][string]$ReportDirectory)
$ErrorActionPreference='Stop'
New-Item -ItemType Directory -Path $ReportDirectory -Force | Out-Null
$target=$null; $parent=$null; $helper=$null
$ranCapture=$false
$checks=New-Object System.Collections.Generic.List[object]
$exe=Join-Path $PackageRoot 'Diagnostics\Monitoring.Diagnostics.Host.exe'
function Sessions {
    $text=(& logman.exe query -ets 2>&1 | Out-String)
    if ($LASTEXITCODE -ne 0) { throw 'Cannot inspect ETW sessions' }
    return $text
}
function Launch([long]$ticks,[string]$name,[bool]$withParent) {
    $arguments=@($target.Id,$ticks,30,'Auto',('"'+(Join-Path $ReportDirectory ($name+'.json'))+'"'))
    if ($withParent) { $arguments+=@($parent.Id,$parent.StartTime.ToUniversalTime().Ticks) }
    $process=Start-Process -FilePath $exe -ArgumentList $arguments -WindowStyle Hidden -PassThru `
        -RedirectStandardOutput (Join-Path $ReportDirectory ($name+'.txt')) `
        -RedirectStandardError (Join-Path $ReportDirectory ($name+'-error.txt'))
    $null=$process.Handle
    return $process
}
function WaitActive($process) {
    $deadline=[DateTime]::UtcNow.AddSeconds(10)
    do {
        if ((Sessions) -match 'SharePointMonitoring\.ProcessActivity\.Kernel') { return }
        if ($process.HasExited) { throw 'Helper exited before its kernel session became active' }
        Start-Sleep -Milliseconds 250
    } while ([DateTime]::UtcNow -lt $deadline)
    throw 'Diagnostic session did not start within deadline'
}
try {
    if ((Sessions) -match 'SharePointMonitoring\.ProcessActivity\.') { throw 'Existing diagnostic session detected; drill refuses to interfere' }
    $target=Start-Process -FilePath (Join-Path $PackageRoot 'Workload\FrameworkWorkload.exe') -ArgumentList '90' -WindowStyle Hidden -PassThru
    $null=$target.Handle
    Start-Sleep -Seconds 1
    $ticks=$target.StartTime.ToUniversalTime().Ticks
    $helper=Launch ($ticks+1) 'wrong-identity' $false
    $ranCapture=$true
    if (-not $helper.WaitForExit(10000)) { throw 'Identity rejection exceeded deadline' }
    $result=Get-Content (Join-Path $ReportDirectory 'wrong-identity.json') -Raw | ConvertFrom-Json
    if ($helper.ExitCode -ne 1 -or $result.status -ne 'Unavailable' -or (Sessions) -match 'SharePointMonitoring\.ProcessActivity\.') { throw 'Identity rejection failed' }
    $checks.Add([pscustomobject]@{ name='pid_start_identity_rejected'; pass=$true })
    $helper.Dispose(); $helper=$null

    $parent=Start-Process -FilePath "$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe" `
        -ArgumentList '-NoProfile -NonInteractive -Command "Start-Sleep -Seconds 60"' -WindowStyle Hidden -PassThru
    $null=$parent.Handle
    $helper=Launch $ticks 'parent-exit' $true
    WaitActive $helper
    $parent.Kill(); $parent.WaitForExit(5000) | Out-Null
    if (-not $helper.WaitForExit(15000)) { throw 'Helper did not stop after supervisor exit' }
    $result=Get-Content (Join-Path $ReportDirectory 'parent-exit.json') -Raw | ConvertFrom-Json
    if ($result.status -ne 'SupervisorExited' -or (Sessions) -match 'SharePointMonitoring\.ProcessActivity\.') { throw 'Supervisor exit left sessions or incorrect result' }
    $checks.Add([pscustomobject]@{ name='supervisor_exit_stops_capture_and_sessions'; pass=$true })
    $helper.Dispose(); $helper=$null

    $helper=Launch $ticks 'helper-crash' $false
    WaitActive $helper
    $helper.Kill(); $helper.WaitForExit(5000) | Out-Null
    $cleanup=Start-Process -FilePath $exe -ArgumentList 'cleanup' -WindowStyle Hidden -PassThru
    try {
        $null=$cleanup.Handle
        if (-not $cleanup.WaitForExit(10000)) { $cleanup.Kill(); throw 'Orphan cleanup exceeded deadline' }
        if ($cleanup.ExitCode -ne 0 -or (Sessions) -match 'SharePointMonitoring\.ProcessActivity\.') { throw 'Orphan session cleanup failed' }
    } finally { $cleanup.Dispose() }
    $checks.Add([pscustomobject]@{ name='helper_crash_orphan_sessions_removed'; pass=$true })
} catch {
    $checks.Add([pscustomobject]@{ name='drill'; pass=$false; error=$_.Exception.Message })
} finally {
    foreach ($process in @($helper,$parent,$target)) {
        if ($process) {
            if (-not $process.HasExited) { $process.Kill(); $process.WaitForExit(5000) | Out-Null }
            $process.Dispose()
        }
    }
    # Only this product's fixed GUID sessions can be cleaned by this command.
    if ($ranCapture -and (Test-Path $exe)) { & $exe cleanup | Out-Null }
    [pscustomobject]@{ machine=$env:COMPUTERNAME; completedUtc=[DateTime]::UtcNow.ToString('o');
        pass=($checks.Count -eq 3 -and @($checks | Where-Object { -not $_.pass }).Count -eq 0);
        checks=$checks.ToArray() } | ConvertTo-Json -Depth 5 | Set-Content (Join-Path $ReportDirectory 'lifecycle-run.json') -Encoding UTF8
}
