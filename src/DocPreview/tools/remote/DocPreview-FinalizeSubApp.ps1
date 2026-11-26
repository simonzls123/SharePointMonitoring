<#
.SYNOPSIS
收尾：清掉诊断用的独立站点（它与子应用共用了同一个 AppPool，导致 in-process 托管互相顶掉），
恢复子应用为标准 in-process 配置，并验证 /docpreview。

.NOTES
  **重要约束（IIS + ANCM）**：in-process 托管下，一个应用程序池同一时刻只能承载一个 ASP.NET Core 应用。
  所以"SharePoint 子应用"和"独立站点"必须各用各的 AppPool，绝不能共用一个。
#>
[CmdletBinding()]
param(
    [string]$AppDir = 'C:\WebApps\DocPreview',
    [string]$SiteName = 'SharePoint - 80',
    [string]$AppName = 'docpreview',
    [string]$AppPoolName = 'DocPreviewPool',
    [string]$DiagSiteToRemove = 'DocPreview',
    [string]$LogFile = 'C:\SharePointMonitoring\tools\docpreview-finalize.log'
)

$lines = New-Object System.Collections.Generic.List[string]
function Say([string]$text) { $lines.Add($text) | Out-Null; Write-Host $text }

function Body([string]$url) {
    $req = [System.Net.HttpWebRequest]::Create($url)
    $req.Timeout = 90000
    try {
        $resp = $req.GetResponse()
        $r = New-Object IO.StreamReader($resp.GetResponseStream())
        $text = $r.ReadToEnd()
        return "HTTP " + [int]$resp.StatusCode + " :: " + $text.Substring(0, [Math]::Min(200, $text.Length))
    } catch [System.Net.WebException] {
        $resp = $_.Exception.Response
        if (-not $resp) { return "ERR " + $_.Exception.Message }
        $r = New-Object IO.StreamReader($resp.GetResponseStream())
        $text = [regex]::Replace($r.ReadToEnd(), '<[^>]+>', ' ')
        $text = [regex]::Replace($text, '\s{2,}', ' | ').Trim()
        return "HTTP " + [int]$resp.StatusCode + " :: " + $text.Substring(0, [Math]::Min(300, $text.Length))
    }
}

try {
    Import-Module WebAdministration -ErrorAction Stop
    Say "== 收尾并验证子应用 $(Get-Date -Format 'HH:mm:ss') =="

    # 1) 删掉诊断站点，消除 AppPool 争用
    if ($DiagSiteToRemove -and (Get-Website -Name $DiagSiteToRemove -ErrorAction SilentlyContinue)) {
        Stop-Website -Name $DiagSiteToRemove -ErrorAction SilentlyContinue
        Remove-Website -Name $DiagSiteToRemove
        Say "已删除诊断站点 $DiagSiteToRemove（它与子应用共用 AppPool，会造成互相顶掉）"
    }

    # 2) 子应用恢复标准 in-process 配置
    $appConfig = Join-Path $AppDir 'web.config'
    $doc = New-Object System.Xml.XmlDocument
    $doc.Load($appConfig)
    $n = $doc.SelectSingleNode('/configuration/system.webServer/aspNetCore')
    $n.SetAttribute('processPath', '.\DocPreview.exe')
    if ($n.GetAttributeNode('arguments')) { $n.RemoveAttribute('arguments') }
    $n.SetAttribute('hostingModel', 'inprocess')
    $n.SetAttribute('stdoutLogEnabled', 'false')
    $n.SetAttribute('requestTimeout', '00:20:00')
    $doc.Save($appConfig)
    Say '子应用 web.config 已恢复：processPath=.\DocPreview.exe / hostingModel=inprocess'

    # 3) 只留子应用使用这个 AppPool
    foreach ($site in Get-Website) {
        $apps = Get-WebApplication -Site $site.Name -ErrorAction SilentlyContinue
        foreach ($a in $apps) {
            if ($a.applicationPool -eq $AppPoolName -and -not ($a.Site -eq $SiteName -and $a.Path -eq "/$AppName")) {
                Say ("警告：$($a.Site)$($a.Path) 也在用 $AppPoolName，请改到别的应用池")
            }
        }
    }

    Restart-WebAppPool -Name $AppPoolName
    Start-Sleep -Seconds 6

    Say '-- 验证 --'
    foreach ($path in @('/health', '/', '/index.html', '/viewer.html')) {
        Say ("  http://localhost/$AppName$path → " + (Body "http://localhost/$AppName$path"))
    }

    Say '-- 最近 ANCM 事件 --'
    Get-WinEvent -FilterHashtable @{ LogName = 'Application'; ProviderName = 'IIS AspNetCore Module V2'; StartTime = (Get-Date).AddMinutes(-10) } -ErrorAction SilentlyContinue |
        Select-Object -First 6 | ForEach-Object { Say ("  [" + $_.TimeCreated.ToString('HH:mm:ss') + "] " + ($_.Message -replace "`r?`n", ' ')) }
} catch {
    Say ("!! 失败：" + $_.Exception.Message)
} finally {
    Say 'done'
    $lines | Set-Content -LiteralPath $LogFile -Encoding UTF8
}
