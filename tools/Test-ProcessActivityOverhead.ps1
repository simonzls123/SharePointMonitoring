<#
.SYNOPSIS
Bounded baseline/capture/baseline comparison on an isolated synthetic workload.
.DESCRIPTION
Measures target throughput and CPU per work unit, not business latency or total ETW overhead.
Never attaches to an existing business process. No dependency installation or dump generation.
#>
[CmdletBinding()]
param([Parameter(Mandatory)][string]$PackageRoot,[Parameter(Mandatory)][string]$ReportDirectory,[switch]$Framework)
$ErrorActionPreference='Stop'
if(Test-Path -LiteralPath $ReportDirectory){throw 'Use a new report directory for every trial'}
New-Item -ItemType Directory -Path $ReportDirectory -Force | Out-Null
$trials=New-Object System.Collections.Generic.List[object]
$target=$null;$launcher=$null;$ranCapture=$false
try {
    $runtime=(Get-Command dotnet.exe).Source
    $diagnostic=Join-Path $PackageRoot 'Diagnostics\Monitoring.Diagnostics.Host.exe'
    foreach($phase in @('baseline-before','capture','baseline-after')) {
        $dir=Join-Path $ReportDirectory $phase;New-Item -ItemType Directory -Path $dir | Out-Null
        $workload=if($Framework){Join-Path $PackageRoot 'Workload\FrameworkWorkload.exe'}else{Join-Path $PackageRoot 'Workload\ProcessActivity.Workload.dll'}
        $exe=if($Framework){$workload}else{$runtime}
        [object[]]$args=if($Framework){@('20')}else{@(('"'+$workload+'"'),'20')}
        $target=Start-Process $exe -ArgumentList $args -WindowStyle Hidden -PassThru -RedirectStandardOutput "$dir\target.txt" -RedirectStandardError "$dir\target-error.txt"
        $null=$target.Handle
        if($phase -eq 'capture') {
            Start-Sleep -Seconds 2
            $target.Refresh();if($target.HasExited){throw 'Target exited before capture'}
            $captureArgs=@(('"'+$diagnostic+'"'),$target.Id,$target.StartTime.ToUniversalTime().Ticks,5,'Auto',('"'+(Join-Path $dir 'evidence.json')+'"'))
            $launcher=Start-Process (Join-Path $PackageRoot 'Supervisor\ProcessActivity.Supervisor.exe') -ArgumentList $captureArgs -WindowStyle Hidden -PassThru -RedirectStandardOutput "$dir\launcher.txt" -RedirectStandardError "$dir\launcher-error.txt"
            $null=$launcher.Handle;$ranCapture=$true
        }
        if(-not $target.WaitForExit(35000)){throw 'Synthetic workload exceeded its deadline'}
        $target.WaitForExit();if($target.ExitCode -ne 0){throw 'Synthetic workload failed'}
        $row=Get-Content "$dir\target.txt" | Where-Object { $_.StartsWith('{') } | Select-Object -Last 1 | ConvertFrom-Json
        if(-not $row -or $row.iterations -le 0){throw 'Missing workload metrics'}
        $trace=$null
        if($phase -eq 'capture') {
            if(-not $launcher.WaitForExit(10000)){throw 'Helper exceeded its deadline'}
            $launcher.WaitForExit();if($launcher.ExitCode -ne 0){throw 'Helper failed'}
            $trace=Get-Content "$dir\evidence.json" -Raw | ConvertFrom-Json
            if($trace.status -ne 'Completed'){throw 'Capture incomplete'}
            $launcher.Dispose();$launcher=$null
        }
        $trials.Add([pscustomobject]@{phase=$phase;iterations=$row.iterations;elapsedSeconds=$row.elapsedSeconds;targetCpuMilliseconds=$row.cpuMilliseconds;
            iterationsPerSecond=($row.iterations/$row.elapsedSeconds);cpuMsPerIteration=($row.cpuMilliseconds/$row.iterations);
            targetPeakMiB=($row.peakWorkingSetBytes/1MB);trace=$trace})
        $target.Dispose();$target=$null
    }
    $baseline=@($trials | Where-Object phase -ne 'capture')
    $capture=$trials | Where-Object phase -eq 'capture'
    $rate=($baseline | Measure-Object iterationsPerSecond -Average).Average
    $cpu=($baseline | Measure-Object cpuMsPerIteration -Average).Average
    $cpuUseful=@($trials | Where-Object { $_.targetCpuMilliseconds -lt 1000 }).Count -eq 0
    $sessions=& logman.exe query -ets 2>&1 | Out-String
    if($LASTEXITCODE -ne 0 -or $sessions -match 'SharePointMonitoring\.ProcessActivity\.') {throw 'ETW cleanup not verified'}
    $trace=$capture.trace
    $quality=$trace.evidence.droppedEvents -eq 0 -and $trace.evidence.malformedEvents -eq 0 -and $trace.kernelEventsLost -eq 0 -and $trace.clrEventsLost -eq 0 -and $trace.realTimeBuffersLost -eq 0
    $summary=[ordered]@{machine=$env:COMPUTERNAME;runtime=$(if($Framework){'NET Framework'}else{'NET 10'});completedUtc=[DateTime]::UtcNow.ToString('o');
        experimentCompleted=$true;eventQualityPass=$quality;etwSessionsClean=$true;
        throughputChangePercent=(100*($capture.iterationsPerSecond/$rate-1));
        targetCpuMeasurementUseful=$cpuUseful;
        targetCpuPerUnitChangePercent=$(if($cpuUseful){100*($capture.cpuMsPerIteration/$cpu-1)}else{$null});
        baselineSpreadPercent=(100*[math]::Abs($baseline[0].iterationsPerSecond-$baseline[1].iterationsPerSecond)/$rate);
        trials=@($trials | Select-Object phase,iterations,elapsedSeconds,iterationsPerSecond,cpuMsPerIteration,targetCpuMilliseconds,targetPeakMiB);
        limitation='One synthetic A/B/A trial; not a business-load or full-Agent overhead acceptance'}
    $summary | ConvertTo-Json -Depth 6 | Set-Content "$ReportDirectory\run.json" -Encoding UTF8
} catch {
    @{machine=$env:COMPUTERNAME;experimentCompleted=$false;error=$_.Exception.Message} | ConvertTo-Json | Set-Content "$ReportDirectory\run.json" -Encoding UTF8
    throw
} finally {
    foreach($process in @($launcher,$target)) {
        if($process){try{if(-not $process.HasExited){$process.Kill();$null=$process.WaitForExit(5000)}}finally{$process.Dispose()}}
    }
    if($ranCapture){& $diagnostic cleanup | Out-Null}
}
