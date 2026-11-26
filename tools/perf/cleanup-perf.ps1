# Cleanup synthetic perf rows (server_id=9999) via sampled batched DELETE
# Doubles as retention-delete lock-safety test (Phase B4): batch 2000 + 100ms gap + live blocked-session sampling, abort if >=8
$ErrorActionPreference='Continue'
$S='192.0.2.6'; $U='sa'; $P=$env:ARCHIVE_SQL_PASSWORD; $DB='SharePointMonitoring'
$ABORT=8
function Blocked { (sqlcmd -S $S -U $U -P $P -d $DB -l 5 -h -1 -W -Q "SET NOCOUNT ON; SELECT COUNT(*) FROM sys.dm_exec_requests WHERE blocking_session_id<>0;" 2>$null | Where-Object { $_ -match '^\d+$' } | Select-Object -First 1) }
$maxBlocked=0; $total=0
while($true){
  $b=[int](Blocked); if($b -gt $maxBlocked){$maxBlocked=$b}
  if($b -ge $ABORT){ Write-Host "ABORT blocked=$b"; break }
  $d = sqlcmd -S $S -U $U -P $P -d $DB -h -1 -W -Q "SET NOCOUNT ON; DELETE TOP (2000) FROM uls_log_raw WHERE server_id=9999; SELECT @@ROWCOUNT;" 2>$null | Where-Object { $_ -match '^\d+$' } | Select-Object -First 1
  $d=[int]$d; $total+=$d
  if($d -lt 2000){ break }
  Start-Sleep -Milliseconds 100
}
Write-Host "deleted uls_log_raw server9999: $total (max blocked observed=$maxBlocked)"
$ds = sqlcmd -S $S -U $U -P $P -d $DB -h -1 -W -Q "SET NOCOUNT ON; DELETE FROM uls_log_summary WHERE server_id=9999; SELECT @@ROWCOUNT;" 2>$null | Where-Object { $_ -match '^\d+$' } | Select-Object -First 1
Write-Host "deleted uls_log_summary server9999: $ds"
$left = sqlcmd -S $S -U $U -P $P -d $DB -h -1 -W -Q "SET NOCOUNT ON; SELECT COUNT(*) FROM uls_log_raw WHERE server_id=9999;" 2>$null | Where-Object { $_ -match '^\d+$' } | Select-Object -First 1
Write-Host "remaining perf rows: $left"
