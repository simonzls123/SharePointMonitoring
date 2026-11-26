<#
.SYNOPSIS
只改 ArchiveOnlineOpen 模块的 web.config appSettings（不碰 DLL），可选回收应用池。

.DESCRIPTION
为什么单独做一个"只改设置"的脚本：重新跑 Deploy-OnlineOpen.ps1 会从 StageDir **重新拷贝 DLL**，
现场 StageDir 里的程序集可能比 bin 里的旧 → 会把已修好的模块降级。本脚本只写 appSettings，
DLL 保持原样。

现场（2026-09-23，SP2019 农场）：模块里 `ArchiveOnlineOpen:SomHost` 还是 `http://192.0.2.1`，
而那台 VM 已经换到 192.0.2.4 / 192.0.2.9 —— 模块用 SOM 判断"这个文件是不是归档占位"
时必然失败，SP 页面点开归档文件就走不到我们的预览。改成**机器名**（Default 区域 AAM，跨 IP 漂移稳定）。

.EXAMPLE
.\tools\Run-OnSharePoint.ps1 -ScriptPath tools\Set-OnlineOpenSettings.ps1 `
    -ScriptArguments '-SomHost http://win-btk47lmfdfj -Recycle' `
    -RemoteHost WIN-BTK47LMFDFJ -LogFile C:\SharePointMonitoring\tools\onlineopen-settings.log -LogDoneMarker onlineopen-settings-done
#>
[CmdletBinding()]
param(
    [string]$WebAppPath = 'C:\inetpub\wwwroot\wss\VirtualDirectories\80',
    [string]$SomHost = '',
    [string]$CenterBaseUrl = '',
    [string]$DocPreviewBaseUrl = '',
    [string]$WopiViewerUrlSrc = '',
    [string]$SitePaths = '',
    [switch]$Recycle,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\onlineopen-settings.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# OnlineOpen 设置 " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8

$webConfig = Join-Path $WebAppPath 'web.config'
if (-not (Test-Path -LiteralPath $webConfig)) { W ('!!! 找不到 ' + $webConfig); W 'onlineopen-settings-done'; exit 2 }
$backup = Join-Path $WebAppPath ('web.config.settings-bak-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
Copy-Item -LiteralPath $webConfig -Destination $backup -Force
W ('web.config 已备份 -> ' + $backup)

[xml]$xml = Get-Content -LiteralPath $webConfig -Raw
$appSettings = $xml.SelectSingleNode('/configuration/appSettings')
if ($null -eq $appSettings) { W '!!! web.config 里没有 <appSettings>'; W 'onlineopen-settings-done'; exit 2 }

$wanted = @{}
if ($SomHost) { $wanted['ArchiveOnlineOpen:SomHost'] = $SomHost }
if ($CenterBaseUrl) { $wanted['ArchiveOnlineOpen:CenterBaseUrl'] = $CenterBaseUrl }
if ($DocPreviewBaseUrl) { $wanted['ArchiveOnlineOpen:DocPreviewBaseUrl'] = $DocPreviewBaseUrl }
if ($WopiViewerUrlSrc) { $wanted['ArchiveOnlineOpen:WopiViewerUrlSrc'] = $WopiViewerUrlSrc }
if ($SitePaths) { $wanted['ArchiveOnlineOpen:SitePaths'] = $SitePaths }
if ($wanted.Count -eq 0) { W '（没有传要修改的键，只做体检）' }

W ''
W '== 修改前 =='
foreach ($k in $wanted.Keys) {
    $n = $appSettings.SelectSingleNode("add[@key='$k']")
    W ("  {0} = {1}" -f $k, $(if ($n) { $n.value } else { '(不存在)' }))
}
foreach ($k in $wanted.Keys) {
    $node = $appSettings.SelectSingleNode("add[@key='$k']")
    if ($null -eq $node) {
        $node = $xml.CreateElement('add')
        $node.SetAttribute('key', $k)
        [void]$appSettings.AppendChild($node)
    }
    $node.SetAttribute('value', $wanted[$k])
}
$xml.Save($webConfig)

W ''
W '== 修改后 =='
[xml]$after = Get-Content -LiteralPath $webConfig -Raw
$allKeys = @('ArchiveOnlineOpen:SomHost','ArchiveOnlineOpen:CenterBaseUrl','ArchiveOnlineOpen:SitePaths','ArchiveOnlineOpen:FailOpen','ArchiveOnlineOpen:DocPreviewBaseUrl','ArchiveOnlineOpen:WopiViewerUrlSrc')
foreach ($k in $allKeys) {
    $n = $after.SelectSingleNode("/configuration/appSettings/add[@key='$k']")
    W ("  {0} = {1}" -f $k, $(if ($n) { $n.value } else { '(不存在)' }))
}

if ($Recycle) {
    try {
        Import-Module WebAdministration -ErrorAction Stop
        $siteName = (Get-ChildItem IIS:\Sites | Where-Object { $_.physicalPath -eq ($WebAppPath + '\') -or $_.physicalPath -eq $WebAppPath } | Select-Object -First 1).Name
        if (-not $siteName) { $siteName = 'SharePoint - 80' }
        $pool = (Get-Item ("IIS:\Sites\" + $siteName)).applicationPool
        W ("回收应用池 " + $pool + "（站点 " + $siteName + "）")
        Restart-WebAppPool -Name $pool
        $t = Get-Item ("IIS:\AppPools\" + $pool)
        W ("  回收后状态 = " + $t.state)
    } catch { W ('回收失败（请手工 iisreset / 回收应用池）：' + $_.Exception.Message) }
}
W 'onlineopen-settings-done'
