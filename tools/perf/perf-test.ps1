# ULS ingest performance test harness (user-authorized: controlled load + live sampling, abort if dangerous)
# - Drives the real center API ingest path at increasing batch sizes, measures end-to-end insert latency
# - Samples shared instance 155 WRITELOG/LOGMGR_QUEUE wait deltas, tempdb, blocked sessions; aborts over threshold
# - Synthetic data clearly marked server_id=9999 / line_key prefix PERFTEST; cleaned up in batches afterward
$ErrorActionPreference = 'Continue'
$api   = 'http://127.0.0.1:5000'
$token = 'demo-agent-token'
$S='192.0.2.6'; $U='sa'; $P=$env:ARCHIVE_SQL_PASSWORD; $DB='SharePointMonitoring'
$PERF_SID = 9999
$ABORT_BLOCKED = 8
$out = Join-Path $env:TEMP 'uls-perf-result.txt'
"== ULS ingest perf test $(Get-Date -Format o) ==" | Out-File $out -Encoding utf8

function Sample-Db {
  $q = "SET NOCOUNT ON; SELECT (SELECT SUM(wait_time_ms) FROM sys.dm_os_wait_stats WHERE wait_type='WRITELOG') AS a,(SELECT SUM(waiting_tasks_count) FROM sys.dm_os_wait_stats WHERE wait_type='WRITELOG') AS b,(SELECT SUM(wait_time_ms) FROM sys.dm_os_wait_stats WHERE wait_type='LOGMGR_QUEUE') AS c,(SELECT COUNT(*) FROM sys.dm_exec_requests WHERE blocking_session_id<>0) AS d,(SELECT CAST(FILEPROPERTY('SharePointMonitoring_log','SpaceUsed')*8.0/1024 AS DECIMAL(12,1))) AS e,(SELECT CAST(SUM(user_object_reserved_page_count+internal_object_reserved_page_count)*8.0/1024 AS DECIMAL(12,1)) FROM tempdb.sys.dm_db_file_space_usage) AS f;"
  for($try=0;$try -lt 2;$try++){
    try {
      $r = sqlcmd -S $S -U $U -P $P -d $DB -l 5 -h -1 -W -s ',' -Q $q 2>$null | Where-Object { $_ -match ',' } | Select-Object -First 1
      if($r){ $p = $r -split ','; return [pscustomobject]@{ wl_ms=[long]$p[0]; wl_cnt=[long]$p[1]; lm_ms=[long]$p[2]; blocked=[int]$p[3]; log_mb=[double]$p[4]; tempdb_mb=[double]$p[5] } }
    } catch { Start-Sleep -Milliseconds 500 }
  }
  return $null
}

function New-UlsBatch([int]$n) {
  $msg = ('X' * 480)
  $items = New-Object System.Collections.Generic.List[object]
  $g = [guid]::NewGuid().ToString('N')
  for($i=0;$i -lt $n;$i++){
    $items.Add(@{ type='uls_log'; payload=@{ serverId=$PERF_SID; timestamp=(Get-Date).ToUniversalTime().ToString('o'); process='perf.exe'; product='PerfTest'; category='Load'; level='Unexpected'; correlationId=$g; message=$msg; serverName='PERFNODE'; occurrenceCount=1; lineKey="PERFTEST-$g-$i" } })
  }
  return @{ batchId="PERF-$g"; agentId='PERF-AGENT'; items=$items }
}

$base = Sample-Db
"baseline: WRITELOG $($base.wl_ms)ms/$($base.wl_cnt)cnt, LOGMGR $($base.lm_ms)ms, blocked $($base.blocked), log_used $($base.log_mb)MB, tempdb $($base.tempdb_mb)MB" | Tee-Object -FilePath $out -Append

$aborted = $false
foreach($size in 100,500,1000,2000){
  $lat = @()
  for($rep=0; $rep -lt 4; $rep++){
    $s = Sample-Db
    if($s -and $s.blocked -ge $ABORT_BLOCKED){ "!! blocked=$($s.blocked) >= $ABORT_BLOCKED, ABORT" | Tee-Object -FilePath $out -Append; $aborted=$true; break }
    $batch = New-UlsBatch $size
    $json = $batch | ConvertTo-Json -Depth 6 -Compress
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    try { Invoke-RestMethod -Uri "$($api)/api/ingest/batch" -Method Post -Body $json -ContentType 'application/json' -Headers @{ 'X-Agent-Token'=$token } -TimeoutSec 140 | Out-Null }
    catch { "  batch $size rep $rep FAILED: $($_.Exception.Message)" | Tee-Object -FilePath $out -Append; continue }
    $sw.Stop(); $lat += $sw.ElapsedMilliseconds
  }
  if($aborted){ break }
  if($lat.Count -gt 0){
    $avg=[math]::Round(($lat | Measure-Object -Average).Average,0); $mn=($lat|Measure-Object -Minimum).Minimum; $mx=($lat|Measure-Object -Maximum).Maximum
    $rps=[math]::Round($size*1000.0/[math]::Max(1,$avg),0)
    "batch ${size}: latency avg=${avg}ms min=${mn}ms max=${mx}ms  -> ~${rps} rows/s" | Tee-Object -FilePath $out -Append
  }
}

$after = Sample-Db
if($after){
  $dwl = $after.wl_ms - $base.wl_ms; $dcnt = $after.wl_cnt - $base.wl_cnt; $dlog = [math]::Round($after.log_mb - $base.log_mb,1)
  "after-load: WRITELOG +${dwl}ms/+${dcnt}cnt, blocked $($after.blocked), log_used $($after.log_mb)MB (+${dlog}), tempdb $($after.tempdb_mb)MB" | Tee-Object -FilePath $out -Append
}

$cnt = sqlcmd -S $S -U $U -P $P -d $DB -h -1 -W -Q "SET NOCOUNT ON; SELECT COUNT(*) FROM uls_log_raw WHERE server_id=$PERF_SID;" 2>$null | Where-Object { $_ -match '^\d+$' } | Select-Object -First 1
"perf rows inserted: $cnt" | Tee-Object -FilePath $out -Append
"== done (aborted=$aborted) ==" | Tee-Object -FilePath $out -Append
