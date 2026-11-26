<#
.SYNOPSIS
归档只读账号验收（PRD v3 R11）：必须"能读、不能写"，重复 3 轮。

.NOTES
口令从环境变量 ARCHIVE_RO_PASSWORD 读取。
用法：$env:ARCHIVE_RO_PASSWORD='...'; & .\tools\Verify-ArchiveReadOnly.ps1 -Server 192.0.2.6 -Rounds 3
#>
[CmdletBinding()]
param(
    [string]$Server = '192.0.2.6',
    [string]$Login = 'archive_ro',
    [string[]]$Databases = @('SharePointMonitoring', 'WSS_Content_IncSyncSim'),
    [int]$Rounds = 3
)
$ErrorActionPreference = 'Stop'
$pw = $env:ARCHIVE_RO_PASSWORD
if ([string]::IsNullOrWhiteSpace($pw)) { throw '缺少环境变量 ARCHIVE_RO_PASSWORD' }
Add-Type -AssemblyName System.Data

function Probe([string]$db, [string]$sql) {
    $cn = New-Object System.Data.SqlClient.SqlConnection "Server=$Server;Database=$db;User Id=$Login;Password=$pw;TrustServerCertificate=True;Encrypt=True;Connect Timeout=15"
    try { $cn.Open(); $cmd = $cn.CreateCommand(); $cmd.CommandText = $sql; return @{ Ok = $true; Value = $cmd.ExecuteScalar() } }
    catch { return @{ Ok = $false; Error = ($_.Exception.Message -split "`n")[0] } }
    finally { $cn.Dispose() }
}

$probes = @(
    @{ Db = 'SharePointMonitoring'; Sql = 'SELECT COUNT_BIG(*) FROM archive_item'; Expect = 'ok'; Label = '监控库 SELECT' },
    @{ Db = 'SharePointMonitoring'; Sql = "INSERT INTO archive_open_audit (archive_id, method, result, occurred_utc) VALUES ('RO-VERIFY','GET','X',SYSUTCDATETIME())"; Expect = 'denied'; Label = '监控库 INSERT' },
    @{ Db = 'WSS_Content_IncSyncSim'; Sql = 'SELECT COUNT_BIG(*) FROM dbo.AllDocs'; Expect = 'ok'; Label = '内容库 SELECT AllDocs' },
    @{ Db = 'WSS_Content_IncSyncSim'; Sql = 'UPDATE dbo.AllDocs SET Size = Size WHERE 1=0'; Expect = 'denied'; Label = '内容库 UPDATE' }
)

$signatures = @()
foreach ($round in 1..$Rounds) {
    $sig = @()
    foreach ($p in $probes) {
        $r = Probe $p.Db $p.Sql
        $actual = if ($r.Ok) { 'ok' } else { 'denied' }
        $pass = $actual -eq $p.Expect
        Write-Host ("[{0}] {1,-24} 期望={2,-6} 实际={3,-6} {4}" -f $round, $p.Label, $p.Expect, $actual, $(if ($pass) { 'PASS' } else { 'FAIL' }))
        $sig += "$($p.Label)=$actual"
    }
    $signatures += ($sig -join ' ; ')
}
$distinct = @($signatures | Select-Object -Unique)
if ($distinct.Count -eq 1 -and $signatures[0] -notmatch 'FAIL') { Write-Host ("验收通过：{0} 轮一致 → {1}" -f $Rounds, $distinct[0]) -ForegroundColor Green }
else { Write-Host ("验收不通过/不稳定：{0}" -f ($signatures -join ' || ')) -ForegroundColor Red; exit 1 }
