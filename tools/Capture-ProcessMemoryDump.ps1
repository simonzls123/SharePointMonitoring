<#
.SYNOPSIS
Capture a full process memory dump for high-CPU/leak/hang forensics.

.DESCRIPTION
Use this only while the process is still in the abnormal state. A dump is a point-in-time
snapshot and can be large; it may contain credentials and business data, so store it in the
controlled forensics directory and delete it according to the local data policy.

If procdump.exe is installed it is used first. Otherwise MiniDumpWriteDump from the built-in
dbghelp.dll is called directly. The process is not terminated.
#>
[CmdletBinding(SupportsShouldProcess = $true, ConfirmImpact = 'High')]
param(
    [string]$ProcessName = 'w3wp',
    [int]$ProcessId = 0,
    [string]$OutputDirectory = 'C:\ProgramData\SharePointMonitoring\Forensics\Dumps',
    [switch]$TopByCpu
)

$ErrorActionPreference = 'Stop'
if ($ProcessId -eq 0 -and [string]::IsNullOrWhiteSpace($ProcessName)) {
    throw '必须提供 -ProcessName 或 -ProcessId'
}
New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null

$processes = if ($ProcessId -gt 0) {
    @(Get-Process -Id $ProcessId -ErrorAction Stop)
} else {
    @(Get-Process -Name $ProcessName -ErrorAction Stop)
}
if ($processes.Count -eq 0) { throw "没有找到进程 $ProcessName" }

if ($TopByCpu) {
    $sample = foreach ($p in $processes) {
        $a = $p.TotalProcessorTime
        Start-Sleep -Milliseconds 500
        $p.Refresh()
        $cpu = ($p.TotalProcessorTime - $a).TotalMilliseconds / 500 * 100 / [Environment]::ProcessorCount
        [pscustomobject]@{ Process = $p; Cpu = [Math]::Round($cpu, 2) }
    }
    $processes = @(($sample | Sort-Object Cpu -Descending | Select-Object -First 1).Process)
}

foreach ($process in $processes) {
    $safeName = ($process.ProcessName -replace '[^\w\.-]', '_')
    $file = Join-Path $OutputDirectory ("{0}-{1}-{2}.dmp" -f $safeName, $process.Id, (Get-Date -Format 'yyyyMMdd-HHmmss'))
    if (-not $PSCmdlet.ShouldProcess("$($process.ProcessName) PID=$($process.Id)", "创建内存转储 $file")) {
        continue
    }
    $meta = Get-CimInstance Win32_Process -Filter "ProcessId=$($process.Id)" -ErrorAction SilentlyContinue
    $startTime = $null
    try { $startTime = $process.StartTime.ToString('o') } catch { }
    $executablePath = $null
    try { $executablePath = $process.MainModule.FileName } catch { $executablePath = $meta.ExecutablePath }
    [pscustomobject]@{
        pid = $process.Id
        name = $process.ProcessName
        startTime = $startTime
        executablePath = $executablePath
        commandLine = $meta.CommandLine
        parentProcessId = $meta.ParentProcessId
        privateBytes = $process.PrivateMemorySize64
        threads = $process.Threads.Count
        handles = $process.HandleCount
        dump = $file
        capturedAtUtc = [DateTime]::UtcNow.ToString('o')
    } | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath ($file + '.json') -Encoding UTF8

    $procdump = Get-Command procdump.exe -ErrorAction SilentlyContinue
    if ($procdump) {
        & $procdump.Source -accepteula -ma $process.Id $file | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "procdump 失败：$LASTEXITCODE" }
    } else {
        Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
public static class MonitoringDumpNative {
    [DllImport("kernel32.dll", SetLastError=true)]
    public static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, int processId);
    [DllImport("kernel32.dll", SetLastError=true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool CloseHandle(IntPtr handle);
    [DllImport("dbghelp.dll", SetLastError=true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool MiniDumpWriteDump(
        IntPtr hProcess, int processId, SafeFileHandle hFile, uint dumpType,
        IntPtr exceptionParam, IntPtr userStreamParam, IntPtr callbackParam);
}
'@ -ErrorAction SilentlyContinue
        $handle = [MonitoringDumpNative]::OpenProcess(0x1F0FFF, $false, $process.Id)
        if ($handle -eq [IntPtr]::Zero) { throw "OpenProcess failed: $([Runtime.InteropServices.Marshal]::GetLastWin32Error())" }
        $fh = [System.IO.File]::Create($file)
        try {
            # MiniDumpWithFullMemory=0x00020000; WithHandleData=0x2; WithThreadInfo=0x1000
            $ok = [MonitoringDumpNative]::MiniDumpWriteDump($handle, $process.Id, $fh.SafeFileHandle,
                [uint32]0x00021022, [IntPtr]::Zero, [IntPtr]::Zero, [IntPtr]::Zero)
            if (-not $ok) { throw "MiniDumpWriteDump failed: $([Runtime.InteropServices.Marshal]::GetLastWin32Error())" }
        } finally {
            $fh.Dispose()
            [void][MonitoringDumpNative]::CloseHandle($handle)
        }
    }
    $item = Get-Item -LiteralPath $file
    $hash = Get-FileHash -LiteralPath $file -Algorithm SHA256
    [pscustomobject]@{
        dump = $file
        bytes = $item.Length
        sha256 = $hash.Hash
        note = 'Dump contains process memory. Store and delete it under the approved forensic retention policy.'
    } | ConvertTo-Json -Depth 4
}
