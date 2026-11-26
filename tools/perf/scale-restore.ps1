# Large-scale restore load test: restore N Archived items (restore -> execute), record success/fail/bug-rate
# Usage: scale-restore.ps1 <N>
param([int]$N = 1000)
$ErrorActionPreference='Continue'
$api='http://127.0.0.1:5000'
$h = @{ 'X-User'='CONTOSO\svc-monitoring'; 'X-Role'='SystemAdmin' }
$S='192.0.2.6'; $U='sa'; $P=$env:ARCHIVE_SQL_PASSWORD; $DB='SharePointMonitoring'
$out = Join-Path $env:TEMP 'scale-restore-result.txt'
function Log($m){ $m | Tee-Object -FilePath $out -Append }
"== scale-restore N=$N $(Get-Date -Format o) ==" | Out-File $out -Encoding utf8

# get N Archived archive_id directly from DB (avoid API paging)
$ids = sqlcmd -S $S -U $U -P $P -d $DB -h -1 -W -Q "SET NOCOUNT ON; SELECT TOP $N ai.archive_id FROM archive_item ai JOIN archive_policy ap ON ap.id=ai.policy_id WHERE ai.status='Archived' AND ap.name LIKE 'ScaleM[_]%' ORDER BY NEWID();" 2>$null | Where-Object { $_ -match '^ARC-' }
Log ("Archived items fetched: $($ids.Count)")
if($ids.Count -eq 0){ Log "no archived items, exit"; return }

$ok=0; $fail=0; $i=0
$sw=[System.Diagnostics.Stopwatch]::StartNew()
foreach($aid in $ids){
  $i++
  try {
    $job = Invoke-RestMethod "$api/api/archive/items/$aid/restore" -Method Post -Body '{"conflictMode":"Overwrite"}' -ContentType 'application/json' -Headers $h -TimeoutSec 60
    if($job.jobId){
      $ex = Invoke-RestMethod "$api/api/archive/jobs/$($job.jobId)/execute" -Method Post -Headers $h -TimeoutSec 120
      if($ex.success){ $ok++ } else { $fail++; if($fail -le 5){ Log ("  FAIL $aid : $($ex.code) $($ex.message)") } }
    } else { $fail++ }
  } catch { $fail++; if($fail -le 5){ Log ("  ERR $aid : $($_.Exception.Message)") } }
  if($i % 200 -eq 0){ $sp=[math]::Round($i/$sw.Elapsed.TotalSeconds,1); Log ("  progress $i/$($ids.Count): ok=$ok fail=$fail (${sp}/s)") }
}
$sw.Stop()
$sec=$sw.Elapsed.TotalSeconds
$rate= if($sec -gt 0){ [math]::Round($ok/$sec,1) } else { 0 }
$bug= if(($ok+$fail) -gt 0){ [math]::Round($fail*100.0/($ok+$fail),3) } else { 0 }
Log ("RESTORE TOTAL: restored=$ok failed=$fail time=$($sec.ToString('N1'))s throughput=${rate}/s bug-rate=${bug}%")
