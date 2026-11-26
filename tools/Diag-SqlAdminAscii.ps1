<#
.SYNOPSIS
Diag (ASCII only): can this Windows account act as SQL sysadmin on 192.0.2.6 ?

.DESCRIPTION
Runs on the center host via the scheduled-task transport (which carries network credentials).
Read-only. Writes C:\SharePointMonitoring\tools\diag-sql-admin.log
#>
[CmdletBinding()]
param(
    [string]$Server = '192.0.2.6',
    [string]$Database = 'SharePointMonitoring',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\diag-sql-admin.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    Write-Host $m
    try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { }
}
Set-Content -LiteralPath $LogPath -Value ("# sql admin probe " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8
W ("Windows identity: " + [System.Security.Principal.WindowsIdentity]::GetCurrent().Name)
Add-Type -AssemblyName System.Data
$cs = "Server=$Server;Database=$Database;Integrated Security=True;TrustServerCertificate=True;Encrypt=False"
try {
    $cn = New-Object System.Data.SqlClient.SqlConnection $cs
    $cn.Open()
    $c = $cn.CreateCommand()
    $c.CommandText = "SELECT SUSER_SNAME(), IS_SRVROLEMEMBER('sysadmin'), IS_SRVROLEMEMBER('securityadmin'), IS_SRVROLEMEMBER('db_owner')"
    $rd = $c.ExecuteReader()
    while ($rd.Read()) {
        W ("login=" + $rd.GetValue(0) + " sysadmin=" + $rd.GetValue(1) + " securityadmin=" + $rd.GetValue(2) + " db_owner=" + $rd.GetValue(3))
    }
    $rd.Close()
    $cn.Close()
    W "connect-ok"
} catch {
    W ("connect failed: " + $_.Exception.Message)
}
W "diag-sql-admin-ascii-done"
