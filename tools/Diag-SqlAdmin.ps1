<#
.SYNOPSIS
Diag: can the current Windows account (integrated) act as SQL sysadmin on the center instance?

.DESCRIPTION
Read-only. If yes, tools\Provision-AgentSqlLogin.ps1 can be used to grant the new server
its own SQL login (required: agent_sql_principal maps one login to exactly one server).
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
Set-Content -LiteralPath $LogPath -Value ("# sql admin diag " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8
W ("当前 Windows 身份: " + [System.Security.Principal.WindowsIdentity]::GetCurrent().Name)
Add-Type -AssemblyName System.Data
foreach ($cs in @(
        ("Server={0};Database={1};Integrated Security=True;TrustServerCertificate=True;Encrypt=False" -f $Server, $Database),
        ("Server={0};Database=master;Integrated Security=True;TrustServerCertificate=True;Encrypt=False" -f $Server))) {
    try {
        $cn = New-Object System.Data.SqlClient.SqlConnection $cs
        $cn.Open()
        $c = $cn.CreateCommand()
        $c.CommandText = "SELECT SUSER_SNAME() AS login_name, IS_SRVROLEMEMBER('sysadmin') AS sysadmin, IS_SRVROLEMEMBER('securityadmin') AS securityadmin"
        $rd = $c.ExecuteReader()
        while ($rd.Read()) { W ("  登录={0} sysadmin={1} securityadmin={2}" -f $rd.GetValue(0), $rd.GetValue(1), $rd.GetValue(2)) }
        $rd.Close()
        $cn.Close()
    } catch { W ("  连接失败（{0}）：{1}" -f ($cs -replace 'Password=[^;]*', 'Password=***'), $_.Exception.Message) }
}
W 'diag-sql-admin-done'
