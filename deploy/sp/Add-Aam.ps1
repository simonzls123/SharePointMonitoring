<#
.SYNOPSIS
给 Web 应用补一条备用访问映射（AAM）。

.DESCRIPTION
现场问题（2026-09-21，2019 农场）：用户给的访问地址是 IP（http://192.0.2.1），
但农场只登记了 http://192.0.2.2 / http://win-btk47lmfdfj 等。
结果：*.aspx 页面能渲染，但 **/_api/ 调用全部 500 "找不到 Web 应用程序"** →
现代界面（文档库是纯 REST 驱动）直接显示"发生错误"。

用法（在 SharePoint 服务器上）：-Url http://192.0.2.1
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$Url,
    [string]$WebApplication = '',
    [string]$Zone = 'Default',
    [ValidateSet('add', 'remove', 'list')][string]$Action = 'add',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\aam-add.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}
try {
    try { Add-PSSnapin Microsoft.SharePoint.PowerShell -ErrorAction Stop } catch { W ('snapin: ' + $_.Exception.Message) }
    if (-not $WebApplication) {
        $WebApplication = (Get-SPWebApplication | Select-Object -First 1).Url
        W ("未指定 Web 应用，用第一个：" + $WebApplication)
    }
    if ($Action -eq 'list') {
        foreach ($a in Get-SPAlternateURL -WebApplication $WebApplication) { W ("  " + $a.IncomingUrl + " zone=" + $a.Zone) }
    }
    elseif ($Action -eq 'add') {
        $exist = @(Get-SPAlternateURL -WebApplication $WebApplication | Where-Object { $_.IncomingUrl.TrimEnd('/') -eq $Url.TrimEnd('/') })
        if ($exist.Count -gt 0) { W ("已存在：" + $Url) }
        else {
            New-SPAlternateURL -Url $Url -WebApplication $WebApplication -Zone $Zone | Out-Null
            W ("已添加 AAM：" + $Url + " zone=" + $Zone)
        }
    }
    else {
        $hit = @(Get-SPAlternateURL -WebApplication $WebApplication | Where-Object { $_.IncomingUrl.TrimEnd('/') -eq $Url.TrimEnd('/') })
        foreach ($a in $hit) { Remove-SPAlternateURL -Identity $a -Confirm:$false | Out-Null; W ("已删除 AAM：" + $a.IncomingUrl) }
    }
    W '--- 当前 AAM ---'
    foreach ($a in Get-SPAlternateURL -WebApplication $WebApplication) { W ("  " + $a.IncomingUrl + " zone=" + $a.Zone) }
} catch { W ('异常: ' + $_.Exception.Message) }
W 'aam-add-done'
