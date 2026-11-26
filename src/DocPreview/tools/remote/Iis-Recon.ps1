<# IIS 侦察（PRD §13 用）：站点/绑定/应用池/子应用/ANCM/SharePoint 探活。 #>
[CmdletBinding()]
param([string]$LogFile = 'C:\SharePointMonitoring\tools\docpreview-iisrecon.log')

$lines = New-Object System.Collections.Generic.List[string]
function Say([string]$text) { $lines.Add($text) | Out-Null; Write-Host $text }

Import-Module WebAdministration -ErrorAction SilentlyContinue

Say '== IIS 站点 =='
Get-WebSite | ForEach-Object {
    $bindings = ($_.Bindings.Collection | ForEach-Object { "$($_.protocol)://$($_.bindingInformation)" }) -join ' | '
    Say ("  [{0}] state={1} path={2}" -f $_.Name, $_.State, $_.PhysicalPath)
    Say ("       bindings: $bindings")
}

Say '== 应用池 =='
Get-WebAppPool | ForEach-Object {
    Say ("  {0}: clr='{1}' identity={2} state={3}" -f $_.Name, $_.managedRuntimeVersion, $_.processModel.identityType, $_.State)
}

Say '== 子应用 =='
Get-WebApplication | ForEach-Object { Say ("  {0}{1} → {2} [{3}]" -f $_.Site, $_.Path, $_.PhysicalPath, $_.applicationPool) }

Say '== ANCM =='
$ancm = 'C:\Program Files\IIS\Asp.Net Core Module\V2\aspnetcorev2.dll'
Say ("  aspnetcorev2.dll: " + (Test-Path $ancm))
$appcmd = Join-Path $env:windir 'system32\inetsrv\appcmd.exe'
$mods = (& $appcmd list config /section:system.webServer/globalModules 2>&1 | Out-String)
Say ("  globalModules 含 AspNetCoreModuleV2: " + ($mods -match 'AspNetCoreModuleV2'))

Say '== SharePoint 探活（本机回环 + Host 头）=='
$spSite = Get-WebSite | Where-Object { $_.PhysicalPath -like '*VirtualDirectories*' } | Select-Object -First 1
if ($spSite) {
    $binding = ($spSite.Bindings.Collection | Where-Object { $_.protocol -eq 'http' } | Select-Object -First 1).bindingInformation
    $parts = $binding -split ':'
    $hostHeader = if ($parts.Count -ge 3) { $parts[2] } else { '' }
    $probeHost = if ($hostHeader -and $hostHeader -ne '*') { $hostHeader } else { 'localhost' }
    Say ("  探测 http://$probeHost/ （站点 $($spSite.Name)）")
    try {
        $r = Invoke-WebRequest "http://$probeHost/" -UseBasicParsing -TimeoutSec 20 -MaximumRedirection 0 -ErrorAction SilentlyContinue
        Say ("  HTTP " + $r.StatusCode + "，长度 " + $r.RawContentLength)
    } catch {
        $resp = $_.Exception.Response
        if ($resp) { Say ("  HTTP " + [int]$resp.StatusCode + "（3xx/401 属正常，说明站点在响应）") }
        else { Say ("  探活失败：" + $_.Exception.Message) }
    }
    Say ("  站点 AppPool: " + $spSite.ApplicationPool)
} else {
    Say '  找不到 SharePoint 站点'
}

Say '== 磁盘 =='
Get-PSDrive -PSProvider FileSystem | Where-Object { $_.Used } | ForEach-Object { Say ("  {0}: 可用 {1:N1} GB" -f $_.Name, ($_.Free / 1GB)) }

Say 'done'
$lines | Set-Content -LiteralPath $LogFile -Encoding UTF8
