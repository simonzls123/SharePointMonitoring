<#
.SYNOPSIS
修 SharePoint 子应用 /docpreview 的 500.19（父站点 web.config 读不到）。

.DESCRIPTION
  IIS 在服务子应用请求时，必须读取**整条配置链**，其中包含父站点的
    C:\inetpub\wwwroot\wss\VirtualDirectories\80\web.config
  该文件的 ACL 只给了 SharePoint 自己的应用池（IIS APPPOOL\SharePoint - 80）读权限，
  所以 DocPreviewPool 的 w3wp 读不到 → HTTP 500.19 / 0x80070005。

  最小授权做法：**只给这一个文件**加 DocPreviewPool 的读权限（不加写、不给目录、不给别的文件），
  这是任何"部署在 SharePoint 站点下的子应用"都绕不开的一步。

  安全说明（要如实告知）：SharePoint 的 web.config 里可能有数据库连接串；
  如果这一点不可接受，就按 PRD §13.4 改用**同机独立 IIS Site**（那样完全没有父级继承）。
#>
[CmdletBinding()]
param(
    [string]$SiteName = 'SharePoint - 80',
    [string]$AppName = 'docpreview',
    [string]$AppPoolName = 'DocPreviewPool',
    [string]$AppDir = 'C:\WebApps\DocPreview',
    [string]$LogFile = 'C:\SharePointMonitoring\tools\docpreview-fixinherit.log'
)

$lines = New-Object System.Collections.Generic.List[string]
function Say([string]$text) { $lines.Add($text) | Out-Null; Write-Host $text }

function Request([string]$path) {
    try {
        $r = Invoke-WebRequest $path -UseBasicParsing -TimeoutSec 60
        return "HTTP $($r.StatusCode) $($r.Content.Substring(0, [Math]::Min(200, $r.Content.Length)))"
    } catch {
        $resp = $_.Exception.Response
        if ($resp) { return "HTTP $([int]$resp.StatusCode)" }
        return "ERR " + $_.Exception.Message
    }
}

try {
    Import-Module WebAdministration -ErrorAction Stop
    Say "== 修父级配置继承 $(Get-Date -Format 'HH:mm:ss') =="

    $siteInfo = Get-WebSite -Name $SiteName
    $parentConfig = Join-Path $siteInfo.PhysicalPath 'web.config'
    Say "父站点 web.config：$parentConfig"
    Say ((& icacls.exe $parentConfig 2>&1 | Out-String).Trim())

    if (Test-Path $parentConfig) {
        Say '只给 DocPreviewPool 授这个文件的读权限（(R)，不加继承、不给目录）…'
        Say ((& icacls.exe $parentConfig /grant "IIS AppPool\${AppPoolName}:(R)" 2>&1 | Out-String).Trim())
    }

    # 子应用 web.config 用 apphost exe（不依赖 PATH 里的 dotnet），保持最小
    $appConfig = Join-Path $AppDir 'web.config'
    [xml]$xml = Get-Content $appConfig -Raw -Encoding UTF8
    $node = $xml.configuration.'system.webServer'.aspNetCore
    if ($node) {
        $node.processPath = '.\DocPreview.exe'
        if ($node.attributes['arguments']) { $node.RemoveAttribute('arguments') }
        $node.stdoutLogEnabled = 'true'      # 先开着，确认起来后再关
        $node.stdoutLogFile = '.\logs\stdout'
        $node.hostingModel = 'inprocess'
        $node.requestTimeout = '00:20:00'
        $xml.Save($appConfig)
        Say '子应用 web.config：processPath=.\DocPreview.exe，stdout 日志已开'
    }

    Restart-WebAppPool -Name $AppPoolName
    Start-Sleep -Seconds 5

    Say '-- 请求 /' + $AppName + '/health --'
    $ok = $false
    foreach ($i in 1..8) {
        $result = Request "http://localhost/$AppName/health"
        Say ("  " + $result)
        if ($result -like 'HTTP 200*') { $ok = $true; break }
        Start-Sleep -Seconds 4
    }

    if (-not $ok) {
        Say '-- 仍然失败：抓 stdout 与 500 正文 --'
        $stdout = Get-ChildItem (Join-Path $AppDir 'logs\stdout*') -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending | Select-Object -First 1
        if ($stdout) { Get-Content $stdout.FullName -Tail 40 | ForEach-Object { Say $_ } } else { Say '（无 stdout 日志）' }
        $req = [System.Net.HttpWebRequest]::Create("http://localhost/$AppName/health")
        try { $resp = $req.GetResponse() } catch [System.Net.WebException] {
            $r = $_.Exception.Response
            if ($r) {
                $reader = New-Object IO.StreamReader($r.GetResponseStream())
                $body = [regex]::Replace($reader.ReadToEnd(), '<[^>]+>', ' ')
                $body = [regex]::Replace($body, '\s{2,}', "`n")
                Say $body.Trim()
            }
        }
    } else {
        Say '子应用已可用'
    }
} catch {
    Say ("!! 失败：" + $_.Exception.Message)
} finally {
    Say 'done'
    $lines | Set-Content -LiteralPath $LogFile -Encoding UTF8
}
