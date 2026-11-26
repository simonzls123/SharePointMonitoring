<#
.SYNOPSIS
用 COREHOST_TRACE 抓宿主程序集解析过程，定位"文件在却加载不到"的原因。
#>
[CmdletBinding()]
param(
    [string]$InstallDir = 'C:\SharePointMonitoring\Agent',
    [string]$DllName = 'Monitoring.Agent.dll',
    [int]$Seconds = 6,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\diag-agent-host-trace.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# 宿主解析跟踪 " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8

$trace = Join-Path $env:TEMP ("corehost-" + [guid]::NewGuid().ToString('N') + ".txt")
$env:COREHOST_TRACE = '1'
$env:COREHOST_TRACEFILE = $trace
$env:COREHOST_TRACE_VERBOSITY = '4'
try {
    $o = Join-Path $env:TEMP ("trace-out-" + [guid]::NewGuid().ToString('N') + ".txt")
    $e = Join-Path $env:TEMP ("trace-err-" + [guid]::NewGuid().ToString('N') + ".txt")
    $p = Start-Process -FilePath 'dotnet' -ArgumentList @((Join-Path $InstallDir $DllName)) -WorkingDirectory $InstallDir -RedirectStandardOutput $o -RedirectStandardError $e -PassThru -WindowStyle Hidden
    Start-Sleep -Seconds $Seconds
    if (-not $p.HasExited) { Stop-Process -Id $p.Id -Force }
} finally {
    Remove-Item Env:\COREHOST_TRACE -ErrorAction SilentlyContinue
    Remove-Item Env:\COREHOST_TRACEFILE -ErrorAction SilentlyContinue
    Remove-Item Env:\COREHOST_TRACE_VERBOSITY -ErrorAction SilentlyContinue
}

W ("trace 文件: {0}  存在={1}  大小={2}" -f $trace, (Test-Path -LiteralPath $trace), $(if (Test-Path -LiteralPath $trace) { (Get-Item -LiteralPath $trace).Length } else { 0 }))
if (Test-Path -LiteralPath $trace) {
    W "== 与 EventLog 相关的解析行 =="
    Select-String -Path $trace -Pattern 'EventLog' | Select-Object -First 25 | ForEach-Object { W ("  " + $_.Line.Trim()) }
    W "== 与 deps/TPA 相关的关键行（前 15 条）=="
    Select-String -Path $trace -Pattern 'deps.json|TPA|Failed to|not found|RID|rid' | Select-Object -First 15 | ForEach-Object { W ("  " + $_.Line.Trim()) }
}
W "diag-agent-host-trace-done"
