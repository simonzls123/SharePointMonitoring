<#
.SYNOPSIS
列出各 SharePoint 农场的网站集（读配置库 dbo.SiteMap），供归档 Agent 的 SiteUrls 配置使用。

.DESCRIPTION
用只读账号 archive_ro 直连配置库（与归档 Agent FastScan 用的是同一个账号）。
默认依次尝试 SharePoint_Config（通常为较新农场）与 SharePoint_Config_2016*。
只读，输出 C:\SharePointMonitoring\tools\sp-sitecollections.log。
#>
[CmdletBinding()]
param(
    [string[]]$ConfigDatabases = @('SharePoint_Config', 'SharePoint_Config_2016_1', 'SharePoint_Config_2016'),
    [string]$Server = '192.0.2.6',
    [string]$User = 'archive_ro',
    [string]$Password = 'REPLACE_WITH_SECRET',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\sp-sitecollections.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    Write-Host $m
    try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { }
}
Set-Content -LiteralPath $LogPath -Value ("# 网站集清单 " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8
Add-Type -AssemblyName System.Data

foreach ($db in $ConfigDatabases) {
    W ("=== {0} ===" -f $db)
    $cs = "Server=$Server;Database=$db;User Id=$User;Password=$Password;TrustServerCertificate=True;Encrypt=False"
    try {
        $cn = New-Object System.Data.SqlClient.SqlConnection $cs
        $cn.Open()
    } catch {
        W ("  连接失败: " + $_.Exception.Message)
        continue
    }
    # SiteMap.Path = 网站集相对路径；HostHeaderIsSiteName 表示整站（HostNamed）
    $sql = @"
SELECT sm.Path, sm.HostHeaderIsSiteName, sm.ApplicationId, sm.DatabaseId
FROM dbo.SiteMap sm
ORDER BY sm.Path
"@
    try {
        $c = $cn.CreateCommand(); $c.CommandText = $sql; $c.CommandTimeout = 60
        $rd = $c.ExecuteReader()
        $n = 0
        while ($rd.Read()) {
            W ("  Path={0}  HostNamed={1}  AppId={2}  DbId={3}" -f $rd.GetValue(0), $rd.GetValue(1), $rd.GetValue(2), $rd.GetValue(3))
            $n++
        }
        $rd.Close()
        W ("  共 {0} 个网站集" -f $n)
    } catch { W ("  查询失败: " + $_.Exception.Message) }
    $cn.Close()
}
W 'list-sitecollections-done'
