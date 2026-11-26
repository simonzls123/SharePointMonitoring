<#
.SYNOPSIS
Safe, bounded CPU anomaly drill: creates one child process that burns CPU for a short
window so the Agent can capture process-level evidence. It does not terminate any
SharePoint/SQL/service process and does not create a memory dump.
#>
[CmdletBinding()]
param(
    [int]$BurnSeconds = 85,
    [int]$Workers = 0,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\drill-process-anomaly.log'
)
$ErrorActionPreference = 'Stop'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# process anomaly drill " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8
$workerCount = if ($Workers -gt 0) { $Workers } else { [Environment]::ProcessorCount }
$burner = Join-Path $env:TEMP ("spm-cpu-burn-" + [guid]::NewGuid().ToString('N') + ".ps1")
$source = @'
Add-Type -TypeDefinition @"
using System;
using System.Threading.Tasks;
public static class SpmCpuBurn {
    public static volatile int Sink;
    public static void Run(int seconds, int workers) {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        Parallel.For(0, workers, _ => {
            ulong x = 1469598103934665603;
            while (DateTime.UtcNow < until) {
                for (var i = 0; i < 10000; i++) x = (x ^ (ulong)i) * 1099511628211;
                Sink = (int)x;
            }
        });
    }
}
"@
[SpmCpuBurn]::Run(__SECONDS__, __WORKERS__)
'@.Replace('__SECONDS__', [string]$BurnSeconds).Replace('__WORKERS__', [string]$workerCount)
[System.IO.File]::WriteAllText($burner, $source, [System.Text.Encoding]::UTF8)
try {
    $p = Start-Process -FilePath 'powershell.exe' -ArgumentList @('-NoProfile','-ExecutionPolicy','Bypass','-File',$burner) -PassThru -WindowStyle Hidden
    W ("burner pid={0} name={1} workers={2} seconds={3}" -f $p.Id, $p.ProcessName, $workerCount, $BurnSeconds)
    $p.WaitForExit()
    W ("burner exit={0} exitCode={1}" -f $p.HasExited, $p.ExitCode)
    W 'process-anomaly-drill-done'
} finally {
    try { Remove-Item -LiteralPath $burner -Force -ErrorAction SilentlyContinue } catch { }
}
