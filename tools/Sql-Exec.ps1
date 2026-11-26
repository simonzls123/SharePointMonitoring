<#
.SYNOPSIS
在中心库上执行一条 SQL（默认只读查询；写入必须显式加 -WriteConfirm）。

.DESCRIPTION
运维用：查 token / 计数 / 清测试数据。用 archive_center 登录（与中心 API 同账号）。

.EXAMPLE
.\Sql-Exec.ps1 -Query "SELECT COUNT(*) FROM sp_audit_event"
.\Sql-Exec.ps1 -Query "DELETE FROM sp_audit_event WHERE dedup_key LIKE 'SELFTEST-%'" -WriteConfirm
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$Query,
    [switch]$WriteConfirm,
    [string]$ConnectionString = 'Server=192.0.2.6;Database=SharePointMonitoring;User Id=archive_center;Password=REPLACE_WITH_SECRET;TrustServerCertificate=True;Encrypt=False',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\sql-exec.log'
)
$ErrorActionPreference = 'Stop'
function W([string]$m) {
    Write-Host $m
    try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { }
}
trap { W ("!!! 异常: " + $_.Exception.Message); exit 1 }
Set-Content -LiteralPath $LogPath -Value ("# sql-exec " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8
W ("SQL: " + $Query)

$isWrite = $Query -match '(?i)^\s*(insert|update|delete|merge|truncate|drop|alter|exec|create)\b'
if ($isWrite -and -not $WriteConfirm) { W "检测到写操作，但未加 -WriteConfirm，已拒绝执行"; exit 2 }

Add-Type -AssemblyName System.Data
$cn = New-Object System.Data.SqlClient.SqlConnection $ConnectionString
$cn.Open()
$cmd = $cn.CreateCommand()
$cmd.CommandText = $Query
$cmd.CommandTimeout = 120
if ($isWrite) {
    $n = $cmd.ExecuteNonQuery()
    W ("受影响行数 = " + $n)
} else {
    $rd = $cmd.ExecuteReader()
    $cols = @()
    for ($i = 0; $i -lt $rd.FieldCount; $i++) { $cols += $rd.GetName($i) }
    W ("列: " + ($cols -join ' | '))
    while ($rd.Read()) {
        $vals = @()
        for ($i = 0; $i -lt $rd.FieldCount; $i++) { $vals += $(if ($rd.IsDBNull($i)) { 'NULL' } else { [string]$rd.GetValue($i) }) }
        W ("  " + ($vals -join ' | '))
    }
    $rd.Close()
}
$cn.Close()
W 'sql-exec-done'
