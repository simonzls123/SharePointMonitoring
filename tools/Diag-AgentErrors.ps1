<#
.SYNOPSIS
Full exception text for agent failures + spool inventory + SqlCollector ingest probe.

.DESCRIPTION
The previous probe only kept the first lines of each event. This one prints the complete
message (including the exception stack) for the two repeating failures:
  - Monitoring.SqlCollector: SQL metric ingest failed (error 2601 = duplicate key)
  - Monitoring.Agent        : failed to save ulscursors.json
Read-only.
#>
[CmdletBinding()]
param(
    [string]$LogPath = 'C:\SharePointMonitoring\tools\diag-agent-errors.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
try { Set-Content -LiteralPath $LogPath -Value ("# agent error detail " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8 } catch { }

W "== newest SqlCollector ingest failure (full message) =="
try {
    $e = Get-WinEvent -FilterHashtable @{ LogName = 'Application'; Level = 3; StartTime = (Get-Date).AddHours(-12) } -MaxEvents 800 -ErrorAction SilentlyContinue |
        Where-Object { $_.ProviderName -eq 'Monitoring.SqlCollector' } | Select-Object -First 1
    if ($e) {
        W ("time=" + $e.TimeCreated + " id=" + $e.Id + " level=" + $e.LevelDisplayName)
        W $e.Message
    } else { W "(no SqlCollector error in last 12h)" }
} catch { W ("read failed: " + $_.Exception.Message) }

W ""
W "== newest Monitoring.Agent ulscursor failure (full message) =="
try {
    $e2 = Get-WinEvent -FilterHashtable @{ LogName = 'Application'; Level = 3; StartTime = (Get-Date).AddHours(-24) } -MaxEvents 800 -ErrorAction SilentlyContinue |
        Where-Object { $_.ProviderName -eq 'SharePointMonitoring.Agent' -and $_.Message -match 'ulscursors' } | Select-Object -First 1
    if ($e2) {
        W ("time=" + $e2.TimeCreated)
        W $e2.Message
    } else { W "(none in last 24h)" }
} catch { W ("read failed: " + $_.Exception.Message) }

W ""
W "== SqlCollector spool inventory =="
$sp = 'C:\ProgramData\SharePointMonitoring\SqlCollector\spool'
if (Test-Path -LiteralPath $sp) {
    $f = Get-ChildItem -LiteralPath $sp -File -ErrorAction SilentlyContinue | Sort-Object LastWriteTime
    foreach ($x in $f) { W ("{0}  {1,8} bytes  {2}" -f $x.LastWriteTime.ToString('MM-dd HH:mm:ss'), $x.Length, $x.Name) }
    $first = $f | Select-Object -First 1
    if ($first) { W ("--- oldest spool body (" + $first.Name + ") ---"); W (Get-Content -LiteralPath $first.FullName -Raw -Encoding UTF8) }
} else { W "(no spool dir)" }

W ""
W "== SqlCollector service environment =="
$svc = Get-CimInstance Win32_Service -Filter "Name='SharePointMonitoring.SqlCollector'" -ErrorAction SilentlyContinue
if ($svc) { W ("state=" + $svc.State + " startName=" + $svc.StartName + " path=" + $svc.PathName) }
W "--- appsettings ---"
$cfg = 'C:\SharePointMonitoring\SqlCollector\appsettings.json'
if (Test-Path -LiteralPath $cfg) { W (Get-Content -LiteralPath $cfg -Raw -Encoding UTF8) }

W ""
W "== open handles on ulscursors.json / spool writability =="
try {
    $st = 'C:\ProgramData\SharePointMonitoring\Agent\state\ulscursors.json'
    $fi = Get-Item -LiteralPath $st
    W ("ulscursors.json size=" + $fi.Length + " write=" + $fi.LastWriteTime)
    $fs = [System.IO.File]::Open($st, 'Open', 'ReadWrite', 'None')
    $fs.Close()
    W "exclusive open OK -> not locked right now"
} catch { W ("exclusive open FAILED: " + $_.Exception.GetType().Name + " " + $_.Exception.Message) }

W ""
W "== did the center actually receive sqlcollector batches today? (local sense only) =="
W ("spool file count = " + (Get-ChildItem -LiteralPath $sp -File -ErrorAction SilentlyContinue).Count)

W ""
W "done"
