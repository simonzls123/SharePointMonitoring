# Isolated SqlBulkCopy micro-benchmark (System.Data.SqlClient, available in PS 5.1)
$ErrorActionPreference='Stop'
$cs = 'Server=192.0.2.6;Database=SharePointMonitoring;User Id=sa;Password=$($env:ARCHIVE_SQL_PASSWORD);TrustServerCertificate=True;Encrypt=False'
$conn = New-Object System.Data.SqlClient.SqlConnection $cs
$conn.Open()

function New-Dt([int]$n){
  $dt = New-Object System.Data.DataTable
  [void]$dt.Columns.Add('server_id',[long]); [void]$dt.Columns.Add('timestamp',[datetime]); [void]$dt.Columns.Add('process',[string]); [void]$dt.Columns.Add('product',[string]); [void]$dt.Columns.Add('category',[string]); [void]$dt.Columns.Add('level',[string]); [void]$dt.Columns.Add('correlation_id',[string]); [void]$dt.Columns.Add('message',[string]); [void]$dt.Columns.Add('server_name',[string]); [void]$dt.Columns.Add('occurrence_count',[int]); [void]$dt.Columns.Add('line_key',[string])
  $msg=('X'*480); $g=[guid]::NewGuid().ToString('N')
  for($i=0;$i -lt $n;$i++){ [void]$dt.Rows.Add(9999,(Get-Date),'perf.exe','PerfTest','Load','Unexpected',$g,$msg,'PERFNODE',1,"BENCH-$g-$i") }
  return $dt
}
function Bulk($table,$dt){
  $b=New-Object System.Data.SqlClient.SqlBulkCopy($conn); $b.DestinationTableName=$table; $b.BatchSize=2000; $b.BulkCopyTimeout=120
  foreach($c in $dt.Columns){ [void]$b.ColumnMappings.Add($c.ColumnName,$c.ColumnName) }
  $sw=[System.Diagnostics.Stopwatch]::StartNew(); $b.WriteToServer($dt); $sw.Stop(); $b.Close()
  return $sw.ElapsedMilliseconds
}

$cmd=$conn.CreateCommand(); $cmd.CommandText='SELECT 1'
$sw=[System.Diagnostics.Stopwatch]::StartNew(); for($i=0;$i -lt 20;$i++){ [void]$cmd.ExecuteScalar() }; $sw.Stop()
Write-Host "RTT (20x SELECT 1): $([math]::Round($sw.ElapsedMilliseconds/20.0,1)) ms/round-trip"

$c1=$conn.CreateCommand(); $c1.CommandText='IF OBJECT_ID(''tempdb..#b'') IS NOT NULL DROP TABLE #b; CREATE TABLE #b (server_id bigint,[timestamp] datetime2,process nvarchar(200),product nvarchar(200),category nvarchar(200),[level] nvarchar(30),correlation_id nvarchar(64),[message] nvarchar(max),server_name nvarchar(100),occurrence_count int,line_key nvarchar(200))'; [void]$c1.ExecuteNonQuery()
Write-Host "T1 heap temp (no index)        2000 rows: $(Bulk '#b' (New-Dt 2000)) ms"
Write-Host "T2 real uls_log_raw (3 idx)    2000 rows: $(Bulk 'uls_log_raw' (New-Dt 2000)) ms"
Write-Host "T2b real uls_log_raw (warm)    2000 rows: $(Bulk 'uls_log_raw' (New-Dt 2000)) ms"
Write-Host "T3 real uls_log_raw            500 rows : $(Bulk 'uls_log_raw' (New-Dt 500)) ms"

$conn.Close()
