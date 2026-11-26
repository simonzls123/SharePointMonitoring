<#
.SYNOPSIS
只读+单批实测：复现 SQL Collector 的"直写存储过程"调用，查清 sql_database_log 为什么一行没有。

.DESCRIPTION
疑点（2026-09-23 代码审查）：`SqlCollectorStoredProcedureWriter.WriteAsync` 只传了 11 个 TVP
（@connections…@ag_replicas），**没有传 @database_logs**；而 `ingest.usp_ingest_sql_collector_batch_v1`
有 13 个参数且都没有默认值。按 SQL Server 语义，缺参数应当直接报 201
（"expects parameter '@database_logs'"）—— 但库里其它 SQL 采集表却是新鲜的。

本脚本在农场机器上按采集器同样的方式调用存储过程两次：
  A) 只传 11 个 TVP（= 现场部署代码的行为）
  B) 补上 @database_logs（= 期望的行为）
用**空数据集**调用，不产生业务数据；只观察 SQL 是否接受这次调用。

.EXAMPLE
.\tools\Run-OnSharePoint.ps1 -ScriptPath .\tools\Diag-SqlCollectorWritePath.ps1 `
  -RemoteHost WIN-0HCOS5TO4J1 -LogFile C:\SharePointMonitoring\tools\diag-sql-writepath.log -LogDoneMarker diag-sql-writepath-done
#>
[CmdletBinding()]
param(
    [string]$Server = '192.0.2.6',
    [string]$Database = 'SharePointMonitoring',
    [string]$Procedure = 'ingest.usp_ingest_sql_collector_batch_v1',
    [string]$CollectorId = 'SQLCOLLECTOR-14',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\diag-sql-writepath.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# diag-sql-writepath " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8
Add-Type -AssemblyName System.Data

$cs = "Server=$Server;Database=$Database;Integrated Security=True;TrustServerCertificate=True;Encrypt=False"

function Get-ProcParams([System.Data.SqlClient.SqlConnection]$cn) {
    # 注意：TVP 的 TypeName 必须带 schema（ingest.SqlConnectionV1），
    # 只写 TYPE_NAME() 会得到不带 schema 的名字，SqlClient 会报"找不到数据类型"。
    $cmd = $cn.CreateCommand()
    $cmd.CommandText = @"
SELECT p.parameter_id, p.name,
       CASE WHEN ty.is_table_type = 1 THEN SCHEMA_NAME(ty.schema_id) + '.' + ty.name
            ELSE TYPE_NAME(p.user_type_id) END AS tname
FROM sys.parameters p
LEFT JOIN sys.types ty ON ty.user_type_id = p.user_type_id
WHERE p.object_id = OBJECT_ID('$Procedure') ORDER BY p.parameter_id
"@
    $rd = $cmd.ExecuteReader(); $rows = @()
    while ($rd.Read()) { $rows += [pscustomobject]@{ Id = [int]$rd['parameter_id']; Name = [string]$rd['name']; TypeName = [string]$rd['tname'] } }
    $rd.Close(); return $rows
}

function New-TvpTable([System.Data.SqlClient.SqlConnection]$cn, [string]$typeName) {
    $cmd = $cn.CreateCommand()
    $cmd.CommandText = @"
SELECT c.name AS col, TYPE_NAME(c.user_type_id) AS tname, c.max_length, c.is_nullable, c.precision, c.scale
FROM sys.table_types t JOIN sys.columns c ON c.object_id = t.type_table_object_id
WHERE t.name = @t ORDER BY c.column_id
"@
    $cmd.Parameters.AddWithValue('@t', $typeName) | Out-Null
    $rd = $cmd.ExecuteReader(); $cols = @()
    while ($rd.Read()) { $cols += [pscustomobject]@{ Name = [string]$rd['col']; Type = [string]$rd['tname']; MaxLength = [int]$rd['max_length']; Nullable = [bool]$rd['is_nullable']; Precision = [int]$rd['precision']; Scale = [int]$rd['scale'] } }
    $rd.Close()
    $dt = New-Object System.Data.DataTable
    foreach ($c in $cols) {
        switch ($c.Type) {
            'bigint'   { $dt.Columns.Add($c.Name, [long]) | Out-Null }
            'int'      { $dt.Columns.Add($c.Name, [int]) | Out-Null }
            'smallint' { $dt.Columns.Add($c.Name, [int16]) | Out-Null }
            'bit'      { $dt.Columns.Add($c.Name, [bool]) | Out-Null }
            'decimal'  { $dt.Columns.Add($c.Name, [decimal]) | Out-Null }
            'datetime2' { $dt.Columns.Add($c.Name, [datetime]) | Out-Null }
            default    { $dt.Columns.Add($c.Name, [string]) | Out-Null }
        }
    }
    return $dt
}

function Invoke-Batch([string]$tag, [bool]$includeDatabaseLogs) {
    W ("== $tag（包含 @database_logs = $includeDatabaseLogs）==")
    try {
        $cn = New-Object System.Data.SqlClient.SqlConnection $cs
        $cn.Open()
        $cmd = $cn.CreateCommand()
        $cmd.CommandType = [System.Data.CommandType]::StoredProcedure
        $cmd.CommandText = $Procedure
        $cmd.CommandTimeout = 60
        # 注意：`$cmd.Parameters.Add(...).Value = $x | Out-Null` 在 PowerShell 里等价于
        # `Value = ($x | Out-Null)` → 实际赋成 $null（现场踩过：报"需要参数 @batch_id 但未提供"）。
        $pBatch = $cmd.Parameters.Add('@batch_id', [System.Data.SqlDbType]::NVarChar, 100)
        $pBatch.Value = ("DIAG-" + (Get-Date -Format 'yyyyMMddHHmmss') + "-" + $tag)
        $pCollector = $cmd.Parameters.Add('@collector_id', [System.Data.SqlDbType]::NVarChar, 100)
        $pCollector.Value = $CollectorId
        foreach ($p in (Get-ProcParams $cn)) {
            if ($p.Id -le 2) { continue }
            if (-not $includeDatabaseLogs -and $p.Name -eq '@database_logs') { continue }
            $dt = New-TvpTable $cn $p.TypeName
            $sp = $cmd.Parameters.Add($p.Name, [System.Data.SqlDbType]::Structured)
            $sp.TypeName = $p.TypeName
            $sp.Value = $dt
        }
        $cmd.ExecuteNonQuery() | Out-Null
        W '  调用成功（存储过程接受这次参数组合）'
        $cn.Close()
    } catch { W ('  !!! 失败: ' + $_.Exception.Message) }
}

Invoke-Batch 'A-no-database-logs' $false
Invoke-Batch 'B-with-database-logs' $true

W 'diag-sql-writepath-done'
