<#
.SYNOPSIS
按 GO 批次执行一个 .sql 升级脚本（可重复执行，逐批打印结果）。

.DESCRIPTION
中心库的升级脚本（sql\NN_*.sql）依赖 GO 分批；SqlClient 不能一次执行含 GO 的脚本。
本工具按行拆分 GO（只认独占一行的 GO，不区分大小写），逐批 ExecuteNonQuery，
任何一批失败立即停止并打印该批前 20 行，便于定位。

写入必须显式加 -WriteConfirm（默认只做 dry-run，打印将执行的批次数）。

.EXAMPLE
.\Apply-SqlFile.ps1 -Path ..\sql\44_sqlcollector_backup_idempotent.sql -WriteConfirm
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$Path,
    [switch]$WriteConfirm,
    [string]$ConnectionString = 'Server=192.0.2.6;Database=SharePointMonitoring;User Id=archive_center;Password=REPLACE_WITH_SECRET;TrustServerCertificate=True;Encrypt=False',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\apply-sql-file.log'
)
$ErrorActionPreference = 'Stop'
function W([string]$m) {
    Write-Host $m
    try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { }
}
trap { W ("!!! 异常: " + $_.Exception.Message); exit 1 }
Set-Content -LiteralPath $LogPath -Value ("# apply-sql-file " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " <- " + $Path) -Encoding UTF8

if (-not (Test-Path -LiteralPath $Path)) { throw "脚本不存在: $Path" }
$lines = Get-Content -LiteralPath $Path -Encoding UTF8

$batches = New-Object System.Collections.Generic.List[string]
$current = New-Object System.Collections.Generic.List[string]
foreach ($line in $lines) {
    if ($line.Trim() -match '^(?i)GO\s*$') {
        $batches.Add(($current -join "`r`n"))
        $current.Clear()
    } else {
        $current.Add($line)
    }
}
if ($current.Count -gt 0) { $batches.Add(($current -join "`r`n")) }
$batches = @($batches | Where-Object { $_.Trim().Length -gt 0 })

W ("批次数 = " + $batches.Count + "，脚本 " + (Get-Item -LiteralPath $Path).Length + " 字节")
if (-not $WriteConfirm) {
    W "未加 -WriteConfirm：dry-run，不执行任何语句。"
    for ($i = 0; $i -lt $batches.Count; $i++) {
        $head = ($batches[$i] -split "`r?`n" | Where-Object { $_.Trim() } | Select-Object -First 1)
        W ("  批 {0,2}: {1}" -f ($i + 1), $head)
    }
    W "apply-sql-file-done"
    exit 0
}

Add-Type -AssemblyName System.Data
$cn = New-Object System.Data.SqlClient.SqlConnection $ConnectionString
$cn.Open()
try {
    # 注意：**不要**设 FireInfoMessageEventOnUserErrors=true。该开关会把严重级别 <=16 的错误
    # 当成 InfoMessage 吞掉、不再抛异常，结果 DDL 失败（例如"拒绝了 CREATE TYPE 权限"）
    # 仍然打印"OK"（2026-09-22 实测踩过）。PRINT 语句本身就会触发 InfoMessage，不需要这个开关。
    $infoHandler = [System.Data.SqlClient.SqlInfoMessageEventHandler] {
        param($sender, $e)
        foreach ($m in $e.Errors) { W ("  [PRINT] " + $m.Message) }
    }
    $cn.add_InfoMessage($infoHandler)

    for ($i = 0; $i -lt $batches.Count; $i++) {
        $cmd = $cn.CreateCommand()
        $cmd.CommandText = $batches[$i]
        $cmd.CommandTimeout = 300
        try {
            $affected = $cmd.ExecuteNonQuery()
            W ("  批 {0,2}/{1} OK（受影响 {2} 行）" -f ($i + 1), $batches.Count, $affected)
        } catch {
            W ("!!! 批 {0}/{1} 失败: {2}" -f ($i + 1), $batches.Count, $_.Exception.Message)
            W "--- 该批内容（前 20 行）---"
            foreach ($l in (($batches[$i] -split "`r?`n") | Select-Object -First 20)) { W ("    " + $l) }
            throw
        } finally { $cmd.Dispose() }
    }
} finally {
    $cn.Close(); $cn.Dispose()
}
W "apply-sql-file-done"
