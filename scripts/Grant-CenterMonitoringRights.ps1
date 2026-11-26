<#
.SYNOPSIS
为"中心（Monitoring.Api / Monitoring.Worker）"创建最小权限 SQL 登录（PRD v3 R11/A21）。

.DESCRIPTION
中心需要读写**监控库**（写任务/审计/告警/汇总），但不需要 DDL、不需要跨库、更不需要 sysadmin。
本脚本：创建/更新登录 → 在监控库建用户 → 授予 db_datareader + db_datawriter + EXECUTE（存储过程）
→ **不**授予 db_owner/db_ddladmin/sysadmin。幂等。

.NOTES
口令从环境变量 CENTER_DB_PASSWORD 读取，不落盘、不回显。
用法：
  $env:CENTER_DB_PASSWORD='<强口令>'
  .\scripts\Grant-CenterMonitoringRights.ps1 -Server 192.0.2.6 -Login archive_center -SaUser sa -SaPassword <sa口令> -Database SharePointMonitoring
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$Server,
    [string]$Login = 'archive_center',
    [Parameter(Mandatory = $true)][string]$SaUser,
    [Parameter(Mandatory = $true)][string]$SaPassword,
    [string]$Database = 'SharePointMonitoring'
)
$ErrorActionPreference = 'Stop'
$pwd = $env:CENTER_DB_PASSWORD
if ([string]::IsNullOrWhiteSpace($pwd)) { throw '缺少环境变量 CENTER_DB_PASSWORD' }

Add-Type -AssemblyName System.Data
function New-Conn([string]$db) {
    New-Object System.Data.SqlClient.SqlConnection "Server=$Server;Database=$db;User Id=$SaUser;Password=$SaPassword;TrustServerCertificate=True;Encrypt=True;Connect Timeout=15"
}
function Exec([System.Data.SqlClient.SqlConnection]$conn, [string]$sql) {
    $cmd = $conn.CreateCommand(); $cmd.CommandText = $sql; $cmd.CommandTimeout = 120; [void]$cmd.ExecuteNonQuery()
}

$master = New-Conn 'master'
try {
    $master.Open()
    $exists = (New-Object System.Data.SqlClient.SqlCommand("SELECT COUNT(*) FROM sys.server_principals WHERE name=N'$Login'", $master)).ExecuteScalar()
    $safe = $pwd.Replace("'", "''")
    if ($exists -eq 0) {
        Exec $master "CREATE LOGIN [$Login] WITH PASSWORD=N'$safe', CHECK_POLICY=ON, CHECK_EXPIRATION=OFF, DEFAULT_DATABASE=[$Database]"
        Write-Host "已创建登录 $Login"
    } else {
        Exec $master "ALTER LOGIN [$Login] WITH PASSWORD=N'$safe', CHECK_POLICY=ON"
        Write-Host "已更新登录 $Login 口令"
    }
    Exec $master "ALTER LOGIN [$Login] ENABLE"
} finally { $master.Dispose() }

$db = New-Conn $Database
try {
    $db.Open()
    Exec $db "IF NOT EXISTS (SELECT 1 FROM sys.database_principals WHERE name=N'$Login') CREATE USER [$Login] FOR LOGIN [$Login]"
    Exec $db "ALTER ROLE [db_datareader] ADD MEMBER [$Login]"
    Exec $db "ALTER ROLE [db_datawriter] ADD MEMBER [$Login]"
    Exec $db "GRANT EXECUTE TO [$Login]"
    # 双保险：显式拒绝 DDL（中心不需要）
    Exec $db "DENY ALTER ANY SCHEMA TO [$Login]"
    Exec $db "DENY CREATE TABLE TO [$Login]"
    Exec $db "DENY CREATE PROCEDURE TO [$Login]"
    Write-Host "[$Database] 已就绪：db_datareader + db_datawriter + EXECUTE（已 DENY DDL）"
} finally { $db.Dispose() }
Write-Host '完成：中心最小权限账号已配置（不含 sysadmin / db_owner / DDL）。'
