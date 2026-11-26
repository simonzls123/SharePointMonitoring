<#
.SYNOPSIS
Read-only agent health probe: archive agent config, warning event messages, service state, spool.

.DESCRIPTION
Answers production questions with raw evidence:
  - what SiteUrls/SiteUrl the archive agent really loaded (comma-joined values are a known footgun)
  - what the repeating Monitoring/SqlCollector event-log WARNINGS actually say
  - service StartType for every agent service (survives reboot?)
  - spool backlog size
Writes to C:\SharePointMonitoring\tools\diag-agent-health.log. Read-only.
#>
[CmdletBinding()]
param(
    [string]$LogPath = 'C:\SharePointMonitoring\tools\diag-agent-health.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
try { Set-Content -LiteralPath $LogPath -Value ("# agent health probe " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8 } catch { }

W "== archive agent config (raw) =="
$cfg = 'C:\SharePointMonitoring\ArchiveAgent\archiveagent.config.json'
if (Test-Path -LiteralPath $cfg) {
    W ("last write: " + (Get-Item -LiteralPath $cfg).LastWriteTime)
    $j = Get-Content -LiteralPath $cfg -Raw -Encoding UTF8 | ConvertFrom-Json
    W ("AgentId          = " + $j.AgentId)
    W ("SiteUrl(single)  = [" + $j.SiteUrl + "]")
    if ($null -eq $j.SiteUrls) { W "SiteUrls         = <absent>" }
    else { W ("SiteUrls         = count " + @($j.SiteUrls).Count + " -> " + ((@($j.SiteUrls) | ForEach-Object { '[' + $_ + ']' }) -join ' ')) }
    W ("FastScan.Enabled = " + $j.FastScan.Enabled + "  Interval=" + $j.FastScan.IntervalSeconds + "  Shard=" + $j.FastScan.ShardIndex + "/" + $j.FastScan.ShardCount + "  GuardDays=" + $j.FastScan.RecentModifyGuardDays)
    W ("WorkerSlots      = " + $j.WorkerSlots + "  MaxConcurrentJobs=" + $j.MaxConcurrentJobs)
    W ("CenterBaseUrl    = " + $j.CenterBaseUrl)
    W ("EnableAudit      = " + $j.EnableAuditCollection + "  AuditSites=" + (@($j.AuditSiteUrls).Count))
} else { W "config not found" }

W ""
W "== agent services (StartType matters for reboot survival) =="
foreach ($n in @('SharePointArchiveAgent', 'SharePointMonitoringAgent', 'Monitoring.Agent', 'SharePointMonitoring.SqlCollector', 'Monitoring.SqlCollector', 'SqlCollector', 'DocPreview')) {
    $s = Get-Service -Name $n -ErrorAction SilentlyContinue
    if ($null -eq $s) { continue }
    $w = Get-CimInstance Win32_Service -Filter ("Name='" + $s.Name + "'") -ErrorAction SilentlyContinue
    W ("{0,-34} {1,-8} StartType={2,-10} StartName={3} PID={4} ExitCode={5}" -f $s.Name, $s.Status, $s.StartType, $w.StartName, $w.ProcessId, $w.ExitCode)
}

W ""
W "== repeating warnings: actual messages (last 6 distinct) =="
try {
    Get-WinEvent -FilterHashtable @{ LogName = 'Application'; Level = 3; StartTime = (Get-Date).AddHours(-6) } -MaxEvents 400 -ErrorAction SilentlyContinue |
        Where-Object { $_.ProviderName -match 'Monitoring|Archive|SqlCollector' } |
        Group-Object ProviderName, { ($_.Message -split "`r?`n")[0] } |
        Sort-Object Count -Descending |
        Select-Object -First 6 |
        ForEach-Object {
            $e = $_.Group[0]
            W ("[" + $e.TimeCreated.ToString('MM-dd HH:mm') + "] x" + $_.Count + " " + $e.ProviderName + " / id=" + $e.Id)
            foreach ($ln in (($e.Message -split "`r?`n") | Where-Object { $_.Trim() } | Select-Object -First 4)) { W ("      " + $ln.Trim()) }
        }
} catch { W ("event read failed: " + $_.Exception.Message) }

W ""
W "== collection module state (remote-config.json) =="
foreach ($p in @('C:\ProgramData\SharePointMonitoring\Agent\state\remote-config.json', 'C:\ProgramData\SharePointMonitoring\SqlCollector\state\remote-config.json')) {
    if (Test-Path -LiteralPath $p) {
        W ("--- " + $p + "  (" + (Get-Item -LiteralPath $p).LastWriteTime + ")")
        W ((Get-Content -LiteralPath $p -Raw -Encoding UTF8))
    }
}

W ""
W "== spool backlog =="
foreach ($d in @('C:\ProgramData\SharePointMonitoring\Agent\spool', 'C:\ProgramData\SharePointMonitoring\SqlCollector\spool')) {
    if (Test-Path -LiteralPath $d) {
        $f = Get-ChildItem -LiteralPath $d -Recurse -File -ErrorAction SilentlyContinue
        W ("{0}: {1} files, {2:N0} bytes" -f $d, $f.Count, (($f | Measure-Object Length -Sum).Sum))
    } else { W ("{0}: <none>" -f $d) }
}

W ""
W "== center reachability from this box =="
foreach ($u in @('http://192.0.2.3:5000/health', 'http://127.0.0.1:5000/health')) {
    try { $r = Invoke-WebRequest $u -UseBasicParsing -TimeoutSec 8; W ("{0} -> {1} {2}" -f $u, $r.StatusCode, ($r.Content -replace "`r?`n", ' ')) }
    catch { W ("{0} -> ERR {1}" -f $u, $_.Exception.Message) }
}

W ""
W "done"
