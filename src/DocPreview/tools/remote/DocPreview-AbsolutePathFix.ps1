<#
.SYNOPSIS
子应用 500 的收尾修正：ANCM 的 processPath 用**绝对路径**。

.NOTES
  实测证据：IIS 日志 win32 状态码 = 2（ERROR_FILE_NOT_FOUND），且完全没有 ANCM 启动事件。
  原因：子应用（IIS Application）下 `.\DocPreview.exe` 是按**站点根目录**解析的，
  而站点根是 SharePoint 的 C:\inetpub\wwwroot\wss\VirtualDirectories\80，那里当然没有 DocPreview.exe。
  独立站点之所以正常，是因为它的站点根 == 应用根。
#>
[CmdletBinding()]
param(
    [string]$AppDir = 'C:\WebApps\DocPreview',
    [string]$AppName = 'docpreview',
    [string]$AppPoolName = 'DocPreviewPool',
    [string]$LogFile = 'C:\SharePointMonitoring\tools\docpreview-absfix.log'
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
        return "HTTP " + [int]$resp.StatusCode + " :: " + $text.Substring(0, [Math]::Min(220, $text.Length))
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
    Say "== 子应用绝对路径修正 $(Get-Date -Format 'HH:mm:ss') =="

    $appConfig = Join-Path $AppDir 'web.config'
    $doc = New-Object System.Xml.XmlDocument
    $doc.Load($appConfig)
    $n = $doc.SelectSingleNode('/configuration/system.webServer/aspNetCore')
    $n.SetAttribute('processPath', "$AppDir\DocPreview.exe")
    if ($n.GetAttributeNode('arguments')) { $n.RemoveAttribute('arguments') }
    $n.SetAttribute('hostingModel', 'inprocess')
    $n.SetAttribute('stdoutLogEnabled', 'true')
    $n.SetAttribute('stdoutLogFile', '.\logs\stdout')
    $n.SetAttribute('requestTimeout', '00:20:00')
    $doc.Save($appConfig)
    Say "processPath = $AppDir\DocPreview.exe（绝对路径）"

    Restart-WebAppPool -Name $AppPoolName
    Start-Sleep -Seconds 6

    foreach ($path in @('/health', '/')) {
        Say ("  http://localhost/$AppName$path → " + (Body "http://localhost/$AppName$path"))
    }

    Say '-- ANCM 事件（最近 5 分钟）--'
    Get-WinEvent -FilterHashtable @{ LogName = 'Application'; ProviderName = 'IIS AspNetCore Module V2'; StartTime = (Get-Date).AddMinutes(-5) } -ErrorAction SilentlyContinue |
        Select-Object -First 6 | ForEach-Object { Say ("  [" + $_.TimeCreated.ToString('HH:mm:ss') + "] " + ($_.Message -replace "`r?`n", ' ')) }

    Say '-- stdout 尾 --'
    $so = Get-ChildItem (Join-Path $AppDir 'logs\stdout*') -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if ($so) { Get-Content $so.FullName -Tail 12 | ForEach-Object { Say ("  " + $_) } } else { Say '  （无）' }
} catch {
    Say ("!! 失败：" + $_.Exception.Message)
} finally {
    Say 'done'
    $lines | Set-Content -LiteralPath $LogFile -Encoding UTF8
}
