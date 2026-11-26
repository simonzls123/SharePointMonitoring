<#
.SYNOPSIS
Measure CPU, memory, and process I/O used by locally installed monitoring components.
.DESCRIPTION
Read-only 60-second sample. CPU is normalized to the whole machine (100% = all cores).
#>
[CmdletBinding()]
param(
    [int]$DurationSeconds = 60,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\measure-monitoring-overhead.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    Write-Host $m
    try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { }
}
Set-Content -LiteralPath $LogPath -Value ("# monitoring overhead " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8

function Get-MonitoringProcesses {
    $rows = @()
    foreach ($p in @(Get-CimInstance Win32_Process -ErrorAction SilentlyContinue)) {
        $cmd = [string]$p.CommandLine
        $name = [string]$p.Name
        $role = $null
        if ($name -ieq 'w3wp.exe' -and $cmd -match 'MonitoringCenterPool') { $role = 'CenterApi' }
        elseif ($cmd -match 'SharePointMonitoring\\(releases\\)?Worker\\') { $role = 'Worker' }
        elseif ($cmd -match 'SharePointMonitoring\\(releases\\)?SqlCollector\\') { $role = 'SqlCollector' }
        elseif ($cmd -match 'SharePointMonitoring\\(releases\\)?Agent\\|SharePointMonitoring\\(releases\\)?WfeAgent\\') { $role = 'WfeAgent' }
        elseif ($name -ieq 'Access.Collector.exe') { $role = 'FarmInventory' }
        if ($role) {
            $gp = Get-Process -Id $p.ProcessId -ErrorAction SilentlyContinue
            if ($gp) {
                $cpuTicks = 0
                $privateMb = $null
                $workingSetMb = $null
                $threads = $null
                try { $cpuTicks = $gp.TotalProcessorTime.TotalMilliseconds } catch { }
                try { $privateMb = [math]::Round($gp.PrivateMemorySize64 / 1MB, 1) } catch { }
                try { $workingSetMb = [math]::Round($gp.WorkingSet64 / 1MB, 1) } catch { }
                try { $threads = $gp.Threads.Count } catch { }
                $rows += [pscustomobject]@{
                    Role = $role
                    Pid = $p.ProcessId
                    Name = $name
                    CpuTicks = $cpuTicks
                    PrivateMb = $privateMb
                    WorkingSetMb = $workingSetMb
                    Threads = $threads
                    ReadBytes = [long]$p.ReadTransferCount
                    WriteBytes = [long]$p.WriteTransferCount
                }
            }
        }
    }
    return $rows
}

$cores = [Math]::Max(1, [Environment]::ProcessorCount)
$before = @(Get-MonitoringProcesses)
if ($before.Count -eq 0) { W '没有找到本机监控进程'; W 'measure-monitoring-overhead-done'; exit 0 }
Start-Sleep -Seconds ([Math]::Max(10, $DurationSeconds))
$after = @(Get-MonitoringProcesses)
foreach ($b in $before) {
    $a = $after | Where-Object { $_.Pid -eq $b.Pid } | Select-Object -First 1
    if (-not $a) { continue }
    $cpu = ($a.CpuTicks - $b.CpuTicks) / ($DurationSeconds * 1000.0) * 100.0 / $cores
    $readKB = ($a.ReadBytes - $b.ReadBytes) / 1024.0 / $DurationSeconds
    $writeKB = ($a.WriteBytes - $b.WriteBytes) / 1024.0 / $DurationSeconds
    W ("{0} pid={1} cpu={2:N2}% private={3}MB working={4}MB threads={5} read={6:N1}KB/s write={7:N1}KB/s" -f `
        $b.Role, $b.Pid, [math]::Round($cpu, 2), $a.PrivateMb, $a.WorkingSetMb, $a.Threads, $readKB, $writeKB)
}
W 'measure-monitoring-overhead-done'
