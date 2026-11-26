<#
.SYNOPSIS
Run the bounded native diagnostic against a synthetic process, never against a business PID.
.DESCRIPTION
Requires Windows x64 and an elevated token with SeSystemProfilePrivilege.
The package contains Diagnostics/ and Workload/ build outputs. No additional software is installed.
Report paths and all process handles are scoped to this run.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PackageRoot,
    [Parameter(Mandatory)][string]$ReportDirectory,
    [ValidateRange(5,20)][int]$Seconds = 5,
    [switch]$Framework,
    [switch]$NestedJob
)
$ErrorActionPreference = 'Stop'
New-Item -ItemType Directory -Path $ReportDirectory -Force | Out-Null
$reportFile = Join-Path $ReportDirectory 'run.json'
$target = $null
$helper = $null
$started = [DateTime]::UtcNow
try {
    $runtime = (Get-Command dotnet.exe -ErrorAction Stop).Source
    $workload = if ($Framework) { Join-Path $PackageRoot 'Workload\FrameworkWorkload.exe' } else {
        Join-Path $PackageRoot 'Workload\ProcessActivity.Workload.dll'
    }
    $diagnostic = Join-Path $PackageRoot 'Diagnostics\Monitoring.Diagnostics.Host.dll'
    if (-not (Test-Path -LiteralPath $workload) -or -not (Test-Path -LiteralPath $diagnostic)) {
        throw 'Package missing Diagnostics or Workload'
    }
    $targetExe = if ($Framework) { $workload } else { $runtime }
    $targetArgs = if ($Framework) { @('50') } else { @(('"' + $workload + '"'), '50') }
    $target = Start-Process -FilePath $targetExe -ArgumentList $targetArgs `
        -WindowStyle Hidden -PassThru -RedirectStandardOutput (Join-Path $ReportDirectory 'workload.txt') `
        -RedirectStandardError (Join-Path $ReportDirectory 'workload-error.txt')
    Start-Sleep -Seconds 2
    $target.Refresh()
    if ($target.HasExited) { throw 'Synthetic workload exited before tracing' }
    $evidenceFile = Join-Path $ReportDirectory 'evidence.json'
    $helperExe = if ($NestedJob) { Join-Path $PackageRoot 'Supervisor\ProcessActivity.Supervisor.exe' } else { $runtime }
    [object[]]$helperArgs = if ($NestedJob) { @(('"' + (Join-Path $PackageRoot 'Diagnostics\Monitoring.Diagnostics.Host.exe') + '"')) } else { @(('"' + $diagnostic + '"')) }
    $helperArgs += @($target.Id,$target.StartTime.ToUniversalTime().Ticks, $Seconds, 'Auto', ('"' + $evidenceFile + '"'))
    $helper = Start-Process -FilePath $helperExe -ArgumentList $helperArgs `
        -WindowStyle Hidden -PassThru -RedirectStandardOutput (Join-Path $ReportDirectory 'helper.txt') `
        -RedirectStandardError (Join-Path $ReportDirectory 'helper-error.txt')
    $null = $helper.Handle # Keep a real process handle; Windows PowerShell otherwise loses ExitCode after exit.
    if (-not $helper.WaitForExit(45000)) {
        $helper.Kill()
        $helper.WaitForExit(5000) | Out-Null
        & $runtime $diagnostic cleanup
        throw 'Diagnostic helper exceeded 45 seconds; owned ETW cleanup attempted'
    }
    $helper.WaitForExit()
    $helper.Refresh()
    if (-not (Test-Path -LiteralPath $evidenceFile)) { throw "No diagnostic evidence produced; launcher exit=$($helper.ExitCode)" }
    $data = Get-Content -LiteralPath $evidenceFile -Raw | ConvertFrom-Json
    $cpuMethods = @($data.evidence.stacks | Where-Object kind -eq Cpu | ForEach-Object { $_.frames.method })
    $allocationMethods = @($data.evidence.stacks | Where-Object kind -eq Allocation | ForEach-Object { $_.frames.method })
    $cpuPass = [bool]($cpuMethods -match 'CalculateInvoiceTotals')
    $memoryPass = [bool]($allocationMethods -match 'BuildReportBuffer')
    $sessions = (& logman.exe query -ets 2>&1 | Out-String)
    if ($LASTEXITCODE -ne 0) { throw 'Unable to verify ETW session cleanup' }
    $sessionsClean = $sessions -notmatch 'SharePointMonitoring\.ProcessActivity\.'
    $qualityPass = $data.evidence.droppedEvents -eq 0 -and $data.evidence.malformedEvents -eq 0 -and
        $data.kernelEventsLost -eq 0 -and $data.clrEventsLost -eq 0 -and $data.realTimeBuffersLost -eq 0
    if ($NestedJob) { $qualityPass = $qualityPass -and $data.helperRelativeJobCpuPercent -eq 20 }
    [pscustomobject]@{
        machine = $env:COMPUTERNAME
        startedUtc = $started.ToString('o')
        completedUtc = [DateTime]::UtcNow.ToString('o')
        helperExitCode = $helper.ExitCode
        targetRuntime = if ($Framework) { 'NET Framework 4.x' } else { 'NET 10' }
        parentJobCpuPercent = if ($NestedJob) { 10 } else { $null }
        helperRelativeJobCpuPercent = $data.helperRelativeJobCpuPercent
        diagnosticStatus = $data.status
        cpuKnownMethodFound = $cpuPass
        allocationKnownMethodFound = $memoryPass
        etwSessionsClean = $sessionsClean
        noLostOrMalformedEvents = $qualityPass
        pass = ($helper.ExitCode -eq 0 -and $data.status -eq 'Completed' -and $cpuPass -and $memoryPass -and $sessionsClean -and $qualityPass)
        evidence = $evidenceFile
    } | ConvertTo-Json | Set-Content -LiteralPath $reportFile -Encoding UTF8
} catch {
    [pscustomobject]@{ machine=$env:COMPUTERNAME; pass=$false; error=$_.Exception.Message;
        completedUtc=[DateTime]::UtcNow.ToString('o') } | ConvertTo-Json |
        Set-Content -LiteralPath $reportFile -Encoding UTF8
    throw
} finally {
    # Only the synthetic target launched by this script may be stopped.
    if ($target) {
        $target.Refresh()
        if (-not $target.HasExited) { $target.Kill(); $target.WaitForExit(5000) | Out-Null }
        $target.Dispose()
    }
    # Do not assume killing the helper stops its ETW sessions. A timeout remains a failed test.
    if ($helper) { $helper.Dispose() }
}
