param([string]$Server='192.0.2.6',[string]$LogPath='C:\SharePointMonitoring\tools\probe-sql-sysinfo.log')
$ErrorActionPreference='Stop'
function W([string]$m){Write-Host $m;try{Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8}catch{}}
Set-Content -LiteralPath $LogPath -Value ('# probe sql sysinfo '+(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8
Add-Type -AssemblyName System.Data
$cn=New-Object System.Data.SqlClient.SqlConnection "Server=$Server;Database=master;Integrated Security=True;TrustServerCertificate=True;Encrypt=False"
$cn.Open()
try{
  foreach($q in @(
    "SELECT TOP 1 physical_memory_kb, virtual_memory_kb, committed_kb FROM sys.dm_os_sys_info",
    "SELECT TOP 1 physical_memory_in_use_kb, memory_utilization_percentage, available_commit_limit_kb FROM sys.dm_os_process_memory",
    "SELECT TOP 5 volume_mount_point, logical_volume_name, total_bytes, available_bytes FROM sys.dm_os_volume_stats(NULL,NULL)"
  )){
    W ('SQL: '+$q)
    $cmd=$cn.CreateCommand();$cmd.CommandText=$q;$cmd.CommandTimeout=30;$rd=$cmd.ExecuteReader()
    $cols=@();for($i=0;$i -lt $rd.FieldCount;$i++){$cols+=$rd.GetName($i)};W ('  cols: '+($cols -join ' | '))
    while($rd.Read()){$vals=@();for($i=0;$i -lt $rd.FieldCount;$i++){$vals+=$(if($rd.IsDBNull($i)){'NULL'}else{[string]$rd.GetValue($i)})};W ('  '+($vals -join ' | '))}
    $rd.Close();$cmd.Dispose()
  }
}finally{$cn.Close();$cn.Dispose()}
W 'probe-sql-sysinfo-done'
