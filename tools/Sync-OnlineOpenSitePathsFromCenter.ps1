<#
.SYNOPSIS
按中心的归档策略，自动生成本机 WFE 的 ArchiveOnlineOpen:SitePaths 白名单并写入 web.config。

.DESCRIPTION
背景（2026-09-22 现场缺陷）：归档占位能不能"在线打开/WebDAV 只读打开"，取决于每台 WFE 上
web.config 的 `ArchiveOnlineOpen:SitePaths` 白名单。它是人工维护的：
192.0.2.1 上原值是 `/sites/ddd`，归档站点 `/sites/CodexArchive` 不在其中 →
模块不接管，WebDAV/浏览器拿到的是 501 字节占位本身（看着"能打开"，内容是坏的）。

本工具把这份白名单变成"从中心策略推导"：
  1) 调中心 /api/archive/policies 取启用策略的 Site 范围；
  2) 用本机 SOM（Get-SPSite）取**本农场**的网站集，两者求交（避免把别的农场的站点写进来）；
  3) 额外保留 -ExtraSitePaths（例如还没建策略但需要预览的站点）；
  4) 备份 web.config → 写入 SitePaths → 回收应用池 → 回读。

建议做成"每次改完策略就跑一遍"的运维步骤（或挂到部署流水线里）。

.EXAMPLE
.\Sync-OnlineOpenSitePathsFromCenter.ps1 -CenterBaseUrl http://192.0.2.3:5000
#>
[CmdletBinding()]
param(
    [string]$CenterBaseUrl = 'http://192.0.2.3:5000',
    [string[]]$ExtraSitePaths = @(),
    [string]$WebConfig = 'C:\inetpub\wwwroot\wss\VirtualDirectories\80\web.config',
    [string]$AppPool = 'SharePoint - 80',
    [switch]$WhatIfOnly,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\sync-onlineopen-sitepaths.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# 同步 SitePaths " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8

W "== 1. 本农场网站集（SOM）=="
Add-PSSnapin Microsoft.SharePoint.PowerShell -ErrorAction SilentlyContinue
$farmSites = @()
try { $farmSites = @(Get-SPSite -Limit All -ErrorAction SilentlyContinue) } catch { W ("  Get-SPSite 失败: " + $_.Exception.Message) }
if ($farmSites.Count -eq 0) { W "  !!! 本机拿不到网站集列表，无法求交；中止（绝不盲写白名单）"; W "sync-onlineopen-sitepaths-done"; exit 1 }
$farmUrls = @{}; $farmPaths = @{}; $farmHosts = @{}
foreach ($s in $farmSites) {
    $u = $s.Url.TrimEnd('/')
    $farmUrls[$u.ToLowerInvariant()] = $true
    try { $farmHosts[([Uri]$s.Url).Host.ToLowerInvariant()] = $true } catch { }
    $p = $s.ServerRelativeUrl.TrimEnd('/')
    if ([string]::IsNullOrWhiteSpace($p)) { $p = '/' }
    $farmPaths[$p.ToLowerInvariant()] = $true
    W ("  {0}" -f $s.Url)
}

W ""
W "== 2. 中心启用策略的站点 =="
$policySites = @()
try {
    $resp = Invoke-RestMethod -Uri ($CenterBaseUrl.TrimEnd('/') + '/api/archive/policies') -Headers @{ 'X-User' = 'sitepaths-sync'; 'X-Role' = 'SystemAdmin' } -TimeoutSec 30
    $rows = if ($resp.PSObject.Properties.Name -contains 'items') { $resp.items } else { $resp }
    $policySites = @($rows | Where-Object { $_.enabled -ne $false -and $_.scopeSiteUrl } | Select-Object -ExpandProperty scopeSiteUrl -Unique)
    foreach ($s in $policySites) { W ("  {0}" -f $s) }
    if ($policySites.Count -eq 0) { W "  （没有启用策略）" }
} catch { W ("  读取策略失败: " + $_.Exception.Message) }

W ""
W "== 3. 求交 + 生成白名单 =="
function ToPath([string]$url) {
    try { $u = [Uri]$url } catch { return $null }
    $p = $u.AbsolutePath.TrimEnd('/')
    if ([string]::IsNullOrWhiteSpace($p)) { $p = '/' }
    return $p
}
$paths = New-Object System.Collections.Generic.List[string]
foreach ($s in $policySites) {
    $abs = $s.TrimEnd('/')
    $inFarm = $farmUrls.ContainsKey($abs.ToLowerInvariant())
    $p = ToPath $s
    if (-not $p) { continue }
    if (-not $inFarm) {
        # 站点 URL 可能带 AAM 的另一个主机名（例如 win-<host> 与 IP）：只有当**该主机也属于本农场**
        # 且路径存在时才算数。否则会把别的农场/演示策略（如 sp.contoso.local/sites/sss）误判进来。
        $host = $null
        try { $host = ([Uri]$s).Host.ToLowerInvariant() } catch { }
        if ($host -and $farmHosts.ContainsKey($host) -and $farmPaths.ContainsKey($p.ToLowerInvariant())) { $inFarm = $true }
    }
    if ($inFarm -and -not $paths.Contains($p)) { $paths.Add($p) }
    W ("  {0} -> {1}  {2}" -f $s, $p, $(if ($inFarm) { '纳入' } else { '跳过（不属于本农场）' }))
}
foreach ($e in $ExtraSitePaths) {
    $v = $e.Trim(); if ($v.Length -gt 0 -and -not $paths.Contains($v)) { $paths.Add($v); W ("  额外保留: " + $v) }
}
if ($paths.Count -eq 0) {
    W "  !!! 白名单会变成空。空值语义是'不限制站点'（模块每个请求都要问中心，靠 CacheSeconds 缓解）。"
    W "  如果这不是你要的，请先建策略或传 -ExtraSitePaths。"
}
$newValue = ($paths -join ',')
W ("  新 SitePaths = [{0}]" -f $newValue)

if ($WhatIfOnly) { W "  -WhatIfOnly：不写 web.config"; W "sync-onlineopen-sitepaths-done"; exit 0 }

W ""
W "== 4. 写入 web.config 并回收应用池 =="
if (-not (Test-Path -LiteralPath $WebConfig)) { W ("  !!! 找不到 " + $WebConfig); W "sync-onlineopen-sitepaths-done"; exit 1 }
$ts = Get-Date -Format 'yyyyMMdd-HHmmss'
Copy-Item -LiteralPath $WebConfig -Destination "$WebConfig.sitepaths-$ts.bak" -Force
$xml = [xml](Get-Content -LiteralPath $WebConfig -Raw)
$node = $xml.SelectSingleNode("//add[@key='ArchiveOnlineOpen:SitePaths']")
if ($node) { W ("  原值 = [{0}]" -f $node.value); $node.value = $newValue }
else {
    $app = $xml.SelectSingleNode('//appSettings')
    $el = $xml.CreateElement('add'); $el.SetAttribute('key', 'ArchiveOnlineOpen:SitePaths'); $el.SetAttribute('value', $newValue)
    [void]$app.AppendChild($el); W "  原值 = <不存在，已新增>"
}
$xml.Save($WebConfig)
W ("  已写入新值 = [{0}]" -f $newValue)
try {
    Import-Module WebAdministration -ErrorAction Stop
    Restart-WebAppPool -Name $AppPool -ErrorAction Stop
    W ("  已回收应用池 " + $AppPool)
} catch { W ("  回收应用池失败: " + $_.Exception.Message) }
$check = (Select-String -Path $WebConfig -Pattern 'ArchiveOnlineOpen:SitePaths').Line.Trim()
W ("  回读: " + $check)
W "sync-onlineopen-sitepaths-done"
