<#
.SYNOPSIS
创建/更新"归档只读"SQL 登录与用户（PRD v3 R11）——FastScan 与访问采集只读使用，绝不授予写权限。

.DESCRIPTION
对每个目标库执行：
  - 若无同名登录则创建 SQL 登录（强制密码策略）；
  - 库内创建用户并加入 db_datareader（**只读**）；
  - 不授予 db_datawriter / db_owner / db_ddladmin；显式 DENY 写操作作为双保险。
幂等：可重复执行。

.NOTES
- 口令从参数或环境变量 ARCHIVE_RO_PASSWORD 读取，不落盘、不回显。
- 用法：
    $env:ARCHIVE_RO_PASSWORD='<strong>'
    .\scripts\Grant-ArchiveReadOnly.ps1 -Server 192.0.2.6 -Login archive_ro -SaUser sa -SaPassword <sa口令> `
        -Databases SharePointMonitoring,WSS_Content_IncSyncSim
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$Server,
    [string]$Login = 'archive_ro',
    [Parameter(Mandatory = $true)][string]$SaUser,
    [Parameter(Mandatory = $true)][string]$SaPassword,
    [string[]]$Databases = @('SharePointMonitoring', 'WSS_Content_IncSyncSim'),
    [switch]$NoDenyWrite
)

$ErrorActionPreference = 'Stop'
$roPassword = $env:ARCHIVE_RO_PASSWORD
if ([string]::IsNullOrWhiteSpace($roPassword)) { throw '缺少环境变量 ARCHIVE_RO_PASSWORD（避免把口令写进脚本/历史）' }

Add-Type -AssemblyName System.Data
function New-Conn([string]$db) {
    New-Object System.Data.SqlClient.SqlConnection "Server=$Server;Database=$db;User Id=$SaUser;Password=$SaPassword;TrustServerCertificate=True;Encrypt=True;Connect Timeout=15"
}
function Exec([System.Data.SqlClient.SqlConnection]$conn, [string]$sql) {
    $cmd = $conn.CreateCommand(); $cmd.CommandText = $sql; $cmd.CommandTimeout = 120; [void]$cmd.ExecuteNonQuery()
}

# ---------- 1. 服务器级登录 ----------
$master = New-Conn 'master'
try {
    $master.Open()
    $exists = (New-Object System.Data.SqlClient.SqlCommand("SELECT COUNT(*) FROM sys.server_principals WHERE name=N'$Login'", $master)).ExecuteScalar()
    if ($exists -eq 0) {
        $safePassword = $roPassword.Replace("'", "''")
        Exec $master "CREATE LOGIN [$Login] WITH PASSWORD=N'$safePassword', CHECK_POLICY=ON, CHECK_EXPIRATION=OFF, DEFAULT_DATABASE=[master]"
        Write-Host "已创建登录 $Login（CHECK_POLICY=ON）"
    } else {
        $safePassword = $roPassword.Replace("'", "''")
        Exec $master "ALTER LOGIN [$Login] WITH PASSWORD=N'$safePassword', CHECK_POLICY=ON"
        Write-Host "已更新登录 $Login 口令"
    }
    Exec $master "ALTER LOGIN [$Login] ENABLE"
} finally { $master.Dispose() }

# ---------- 2. 逐库授权（只读） ----------
foreach ($db in $Databases) {
    $conn = New-Conn $db
    try {
        $conn.Open()
        Exec $conn "IF NOT EXISTS (SELECT 1 FROM sys.database_principals WHERE name=N'$Login') CREATE USER [$Login] FOR LOGIN [$Login]"
        # 修复历史误配：早期版本用过 DENY CONTROL（它包含 CONNECT，会导致账号连不上库），此处显式撤销
        try { Exec $conn "REVOKE CONTROL ON DATABASE::[$db] FROM [$Login]" } catch { }
        try { Exec $conn "REVOKE ALTER ON DATABASE::[$db] FROM [$Login]" } catch { }
        Exec $conn "GRANT CONNECT TO [$Login]"   # 显式授权连接
        Exec $conn "ALTER ROLE [db_datareader] ADD MEMBER [$Login]"
        try { Exec $conn "ALTER ROLE [db_datawriter] DROP MEMBER [$Login]" } catch { }
        if (-not $NoDenyWrite) {
            # 双保险：显式拒绝写。
            # 注意：**不能 DENY CONTROL**——CONTROL 在权限层级中包含 CONNECT，
            # DENY CONTROL 会导致该账号连数据库都连不上（实测："无法打开登录所请求的数据库"）。
            Exec $conn "DENY INSERT, UPDATE, DELETE ON DATABASE::[$db] TO [$Login]"
            Exec $conn "DENY ALTER, CREATE TABLE, CREATE VIEW, CREATE PROCEDURE, CREATE FUNCTION ON DATABASE::[$db] TO [$Login]"
        }
        $roles = (New-Object System.Data.SqlClient.SqlCommand(
            "SELECT r.name FROM sys.database_role_members m JOIN sys.database_principals r ON r.principal_id=m.role_principal_id JOIN sys.database_principals u ON u.principal_id=m.member_principal_id WHERE u.name=N'$Login'", $conn)).ExecuteReader()
        $list = @(); while ($roles.Read()) { $list += $roles[0] }; $roles.Close()
        Write-Host ("[{0}] 用户已就绪，角色：{1}" -f $db, (($list | Sort-Object) -join ', '))
    } finally { $conn.Dispose() }
}
Write-Host '完成：归档只读账号已按最小权限配置（仅 SELECT）。'
