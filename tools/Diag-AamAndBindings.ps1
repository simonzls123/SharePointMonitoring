<#
.SYNOPSIS
只读诊断：IIS 站点绑定 + SharePoint AAM（备用访问映射）+ 本机 IP。

.DESCRIPTION
测试机是 VM，IP 会变（实测 192.0.2.1 → 192.0.2.4），变了以后
SharePoint 的 AAM 与 IIS 绑定就成了旧地址，用户端 URL 直接打不开。
本脚本用于"改之前先看清现场"。
#>
[CmdletBinding()]
param(
    [string]$LogPath = 'C:\SharePointMonitoring\tools\diag-aam-bindings.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    Write-Host $m
    try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { }
}
try { Set-Content -LiteralPath $LogPath -Value ("# aam/bindings diag " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8 } catch { }

W ("主机={0} 时间={1}" -f $env:COMPUTERNAME, (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'))

W ''
W '== 本机 IPv4 =='
try {
    Get-NetIPAddress -AddressFamily IPv4 | Where-Object { $_.IPAddress -ne '127.0.0.1' } |
        ForEach-Object { W ('  {0}  ({1})' -f $_.IPAddress, $_.InterfaceAlias) }
} catch { W ('  读取失败: ' + $_.Exception.Message) }

W ''
W '== DNS 主机名解析 =='
try {
    $ips = @()
    foreach ($a in [System.Net.Dns]::GetHostAddresses($env:COMPUTERNAME)) { $ips += $a.IPAddressToString }
    W ('  {0} -> {1}' -f $env:COMPUTERNAME, ($ips -join ', '))
} catch { W ('  解析失败: ' + $_.Exception.Message) }

W ''
W '== IIS 站点绑定 =='
try {
    Import-Module WebAdministration -ErrorAction Stop
    foreach ($s in (Get-ChildItem IIS:\Sites)) {
        $b = ($s.Bindings.Collection | ForEach-Object { $_.bindingInformation + ' [' + $_.protocol + ']' }) -join ' ; '
        W ('  {0,-12} state={1,-8} bindings={2}' -f $s.Name, $s.State, $b)
    }
} catch { W ('  读取 IIS 失败: ' + $_.Exception.Message) }

W ''
W '== SharePoint AAM（Get-SPAlternateURL） =='
try {
    Add-PSSnapin Microsoft.SharePoint.PowerShell -ErrorAction Stop
    foreach ($u in (Get-SPAlternateURL)) {
        W ('  {0,-45} zone={1,-14} type={2}' -f $u.PublicUrl, $u.Zone, $u.Type)
    }
} catch { W ('  读取 AAM 失败: ' + $_.Exception.Message) }

W ''
W '== Web 应用 =='
try {
    foreach ($wa in (Get-SPWebApplication)) {
        W ('  {0} zones={1}' -f $wa.Url, (($wa.Zones | ForEach-Object { $_ }) -join ','))
        try { W ('      apppool={0} id={1}' -f $wa.ApplicationPool.Name, $wa.Id) } catch { }
    }
} catch { W ('  读取 Web 应用失败: ' + $_.Exception.Message) }

W ''
W '== 网站集 =='
try {
    Get-SPSite -Limit 30 | ForEach-Object { W ('  {0}  ({1})' -f $_.Url, $_.Owner.LoginName) }
} catch { W ('  读取网站集失败: ' + $_.Exception.Message) }

W 'diag-aam-bindings-done'
