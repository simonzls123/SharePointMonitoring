<#
.SYNOPSIS
Run the SqlCollector Top SQL query with integrated authentication and return the
full SQL Server error. Read-only; used to diagnose a failed TopSql module.
#>
[CmdletBinding()]
param(
    [string]$Server = '192.0.2.6',
    [string]$Database = 'master',
    [int]$TopN = 20,
    [int]$TimeoutSeconds = 60,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\diag-sql-top-query.log'
)
$ErrorActionPreference = 'Stop'
function W([string]$m) {
    Write-Host $m
    try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { }
}
Set-Content -LiteralPath $LogPath -Value ("# top query probe " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8
$top = [Math]::Max(1, [Math]::Min($TopN, 200))
$sql = @"
SELECT TOP ($top)
    CONVERT(varchar(64), qs.query_hash, 1) AS query_hash,
    DB_NAME(st.dbid) AS database_name,
    qs.execution_count AS execution_count,
    qs.total_worker_time/1000 AS total_worker_ms,
    qs.total_elapsed_time/1000 AS total_elapsed_ms,
    qs.total_logical_reads AS total_logical_reads,
    qs.total_logical_writes AS total_logical_writes,
    qs.total_worker_time/NULLIF(qs.execution_count,0)/1000 AS avg_worker_ms,
    qs.total_elapsed_time/NULLIF(qs.execution_count,0)/1000 AS avg_elapsed_ms,
    SUBSTRING(st.text, 1, 2000) AS sql_text,
    CAST(qp.query_plan AS nvarchar(max)) AS query_plan
FROM (
    SELECT TOP ($($top * 20)) *
    FROM sys.dm_exec_query_stats
    WHERE last_execution_time >= DATEADD(HOUR, -24, SYSUTCDATETIME())
    ORDER BY total_worker_time DESC
) qs
CROSS APPLY sys.dm_exec_sql_text(qs.sql_handle) st
OUTER APPLY sys.dm_exec_query_plan(qs.plan_handle) qp
WHERE st.dbid IS NOT NULL
  AND HAS_DBACCESS(DB_NAME(st.dbid)) = 1
ORDER BY total_worker_ms DESC;
"@
Add-Type -AssemblyName System.Data
$cn = New-Object System.Data.SqlClient.SqlConnection("Server=$Server;Database=$Database;Integrated Security=True;TrustServerCertificate=True;Encrypt=False")
try {
    $cn.Open()
    $cmd = $cn.CreateCommand()
    $cmd.CommandText = $sql
    $cmd.CommandTimeout = [Math]::Max(5, $TimeoutSeconds)
    try {
        $table = New-Object System.Data.DataTable
        $table.Load($cmd.ExecuteReader())
        W ("rows={0}" -f $table.Rows.Count)
        $table.Rows | Select-Object -First 5 | ForEach-Object {
            W ("database={0} hash={1} cpu_ms={2}" -f $_['database_name'], $_['query_hash'], $_['total_worker_ms'])
        }
    } catch {
        W ("FAIL: " + $_.Exception.Message)
        if ($_.Exception.InnerException) { W ("INNER: " + $_.Exception.InnerException.Message) }
        throw
    } finally {
        $cmd.Dispose()
    }
} finally {
    $cn.Dispose()
}
W 'diag-sql-top-query-done'
