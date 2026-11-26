<#
.SYNOPSIS
看 SharePoint 父站点 web.config 里会被子应用继承的关键节，并试两种修正（绝对路径 / 先停掉继承自父级的 handler 干扰）。
#>
[CmdletBinding()]
param(
    [string]$SiteName = 'SharePoint - 80',
    [string]$AppName = 'docpreview',
    [string]$AppPoolName = 'DocPreviewPool',
    [string]$AppDir = 'C:\WebApps\DocPreview',
    [string]$LogFile = 'C:\SharePointMonitoring\tools\docpreview-parentconfig.log'
)

$lines = New-Object System.Collections.Generic.List[string]
function Say([string]$text) { $lines.Add($text) | Out-Null; Write-Host $text }

function Body([string]$url) {
    $req = [System.Net.HttpWebRequest]::Create($url)
    $req.Timeout = 60000
    try {
        $resp = $req.GetResponse()
        $r = New-Object IO.StreamReader($resp.GetResponseStream())
        return "HTTP " + [int]$resp.StatusCode + " :: " + $r.ReadToEnd().Substring(0, 200)
    } catch [System.Net.WebException] {
        $resp = $_.Exception.Response
        if (-not $resp) { return "ERR " + $_.Exception.Message }
        $r = New-Object IO.StreamReader($resp.GetResponseStream())
        $text = [regex]::Replace($r.ReadToEnd(), '<[^>]+>', ' ')
        $text = [regex]::Replace($text, '\s{2,}', ' | ')
        return "HTTP " + [int]$resp.StatusCode + " :: " + $text.Trim().Substring(0, [Math]::Min(400, $text.Trim().Length))
    }
}

try {
    Import-Module WebAdministration -ErrorAction Stop
    Say "== 父级继承分析 $(Get-Date -Format 'HH:mm:ss') =="

    $site = Get-WebSite -Name $SiteName
    $parentConfig = Join-Path $site.PhysicalPath 'web.config'
    [xml]$xml = Get-Content $parentConfig -Raw -Encoding UTF8
    $sws = $xml.configuration.'system.webServer'
    Say "父站点 web.config：$parentConfig"
    Say ("  含 system.webServer 节：" + [bool]$sws)
    if ($sws) {
        Say ("  handlers 节点数：" + $sws.handlers.ChildNodes.Count + "；是否有 <clear/>：" + [bool]($sws.handlers.ChildNodes | Where-Object { $_.Name -eq 'clear' }))
        Say ("  modules 节点数：" + $sws.modules.ChildNodes.Count + "；是否有 <clear/>：" + [bool]($sws.modules.ChildNodes | Where-Object { $_.Name -eq 'clear' }) +
             "；runAllManagedModulesForAllRequests=" + $sws.modules.runAllManagedModulesForAllRequests)
        Say ("  httpErrors existingResponse=" + $sws.httpErrors.existingResponse + " errorMode=" + $sws.httpErrors.errorMode)
        Say ("  security/authentication：" + ($sws.security.authentication.ChildNodes | ForEach-Object { $_.Name + '=' + $_.enabled }) -join ', ')
        Say ("  aspNetCore 节点：" + [bool]$sws.aspNetCore)
        Say ("  validation validateIntegratedModeConfiguration=" + $xml.configuration.'system.web'.httpRuntime + " / trust=" + $xml.configuration.'system.web'.trust.level)
    }

    $appConfig = Join-Path $AppDir 'web.config'
    $exePath = "$AppDir\DocPreview.exe"

    function Set-Node([string]$hostingModel, [string]$processPath) {
        $doc = New-Object System.Xml.XmlDocument
        $doc.Load($appConfig)
        $n = $doc.SelectSingleNode('/configuration/system.webServer/aspNetCore')
        if (-not $n) { throw 'web.config 里没有 aspNetCore 节点' }
        $n.SetAttribute('processPath', $processPath)
        $n.SetAttribute('hostingModel', $hostingModel)
        $n.SetAttribute('stdoutLogEnabled', 'true')
        $n.SetAttribute('stdoutLogFile', '.\logs\stdout')
        $n.SetAttribute('requestTimeout', '00:20:00')
        $doc.Save($appConfig)
    }

    Say '-- 试验 1：in-process + 绝对 exe 路径 --'
    Set-Node 'inprocess' $exePath
    Restart-WebAppPool -Name $AppPoolName
    Start-Sleep -Seconds 6
    Say ("  /$AppName/health → " + (Body "http://localhost/$AppName/health"))

    Say '-- 试验 2：out-of-process（ANCM 拉起独立进程，绕开父级继承对 in-process 加载器的影响）--'
    Set-Node 'outofprocess' $exePath
    Restart-WebAppPool -Name $AppPoolName
    Start-Sleep -Seconds 8
    $result = Body "http://localhost/$AppName/health"
    Say ("  /$AppName/health → " + $result)
    if ($result -notlike 'HTTP 200*') {
        Say '-- 试验 3：out-of-process + dotnet 托管 --'
        Set-Node 'outofprocess' 'dotnet'
        $doc = New-Object System.Xml.XmlDocument
        $doc.Load($appConfig)
        $doc.SelectSingleNode('/configuration/system.webServer/aspNetCore').SetAttribute('arguments', '.\DocPreview.dll')
        $doc.Save($appConfig)
        Restart-WebAppPool -Name $AppPoolName
        Start-Sleep -Seconds 8
        Say ("  /$AppName/health → " + (Body "http://localhost/$AppName/health"))
    }

    Say '-- 当前子应用 web.config --'
    Get-Content $appConfig -Raw | ForEach-Object { Say $_ }

    Say '-- stdout 日志尾 --'
    $so = Get-ChildItem (Join-Path $AppDir 'logs\stdout*') -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if ($so) { Get-Content $so.FullName -Tail 25 | ForEach-Object { Say ("  " + $_) } } else { Say '  （无）' }

    Say '-- ANCM 事件（最近 20 分钟）--'
    Get-WinEvent -FilterHashtable @{ LogName = 'Application'; StartTime = (Get-Date).AddMinutes(-20) } -ErrorAction SilentlyContinue |
        Where-Object { $_.ProviderName -match 'AspNetCore|WAS|W3SVC' } | Select-Object -First 10 |
        ForEach-Object { Say ("  [" + $_.TimeCreated.ToString('HH:mm:ss') + "][" + $_.ProviderName + "] " + ($_.Message -replace "`r?`n", ' | ')) }
} catch {
    Say ("!! 失败：" + $_.Exception.Message)
} finally {
    Say 'done'
    $lines | Set-Content -LiteralPath $LogFile -Encoding UTF8
}
