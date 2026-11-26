<#
.SYNOPSIS
按 PRD §13.4 / §13.8 落地：DocPreview 用**同机独立 IIS Site + 独立 AppPool** 部署，并回滚 /docpreview 子应用。

.DESCRIPTION
  为什么走独立站点（有实测证据）：
    · /docpreview 作为 SharePoint 站点的子应用时，请求在 IIS 层就失败（日志 sc-status=500 sc-substatus=0 win32=2）。
    · 同一物理目录、同一 AppPool、同样 web.config，做成**独立 IIS Site** 时 /health 返回 200 且转换可用。
    · PRD §13.8 明确：父子继承无法稳定隔离时，应切换到同机独立 IIS Site，而不是继续改 SharePoint 配置去适配。
  同时按 §14.13 回滚：删除 /docpreview 子应用、撤销对 SharePoint web.config 的临时授权 —— 证明"停用子应用不影响 SharePoint 本体"。
#>
[CmdletBinding()]
param(
    [string]$AppDir = 'C:\WebApps\DocPreview',
    [string]$SiteName = 'DocPreview',
    [string]$AppPoolName = 'DocPreviewPool',
    [int]$Port = 8080,
    [string]$HostHeader = '',
    [string]$SharePointSiteName = 'SharePoint - 80',
    [string]$SubAppToRemove = 'docpreview',
    [string]$LogFile = 'C:\SharePointMonitoring\tools\docpreview-standalone-deploy.log'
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
    Say "== DocPreview 独立 IIS Site 部署 $(Get-Date -Format 'HH:mm:ss') =="

    # 1) 回滚子应用（PRD §14.13：删掉不应影响 SharePoint 本体）
    $sub = Get-WebApplication -Site $SharePointSiteName -Name $SubAppToRemove -ErrorAction SilentlyContinue
    if ($sub) {
        Remove-WebApplication -Site $SharePointSiteName -Name $SubAppToRemove
        Say "已移除子应用 /$SubAppToRemove（回滚，SharePoint 本体不受影响）"
    } else { Say "子应用 /$SubAppToRemove 不存在，跳过" }

    # 2) 撤销对 SharePoint web.config 的临时授权（那是排查子应用时加的，独立站点不需要）
    $spConfig = 'C:\inetpub\wwwroot\wss\VirtualDirectories\80\web.config'
    if (Test-Path $spConfig) {
        Say '撤销 SharePoint web.config 上给 DocPreviewPool 的临时读权限…'
        Say ((& icacls.exe $spConfig /remove:g "IIS AppPool\$AppPoolName" 2>&1 | Out-String).Trim())
    }

    # 3) 独立站点 + 独立应用池
    if (-not (Test-Path "IIS:\AppPools\$AppPoolName")) { New-WebAppPool -Name $AppPoolName | Out-Null }
    Set-ItemProperty "IIS:\AppPools\$AppPoolName" managedRuntimeVersion ''
    Set-ItemProperty "IIS:\AppPools\$AppPoolName" processModel.identityType 'ApplicationPoolIdentity'
    Set-ItemProperty "IIS:\AppPools\$AppPoolName" startMode 'AlwaysRunning'

    if (Get-Website -Name $SiteName -ErrorAction SilentlyContinue) {
        Remove-Website -Name $SiteName
        Say "已删除旧站点 $SiteName"
    }
    if ($HostHeader) {
        New-Website -Name $SiteName -PhysicalPath $AppDir -Port $Port -HostHeader $HostHeader -ApplicationPool $AppPoolName -Force | Out-Null
    } else {
        New-Website -Name $SiteName -PhysicalPath $AppDir -Port $Port -ApplicationPool $AppPoolName -Force | Out-Null
    }
    Start-Website -Name $SiteName
    Say "站点 $SiteName 已创建：http://$(if ($HostHeader) { $HostHeader } else { '+' }):$Port/ → $AppDir（应用池 $AppPoolName）"

    # 4) 子应用 web.config 回到相对路径（独立站点下相对路径就是应用根，官方推荐写法）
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

    Restart-WebAppPool -Name $AppPoolName
    Start-Sleep -Seconds 6

    Say '-- 验证 --'
    foreach ($path in @('/health', '/', '/index.html', '/viewer.html', '/assets/app.css')) {
        Say ("  http://localhost:$Port$path → " + (Body "http://localhost:$Port$path"))
    }
} catch {
    Say ("!! 失败：" + $_.Exception.Message)
} finally {
    Say 'done'
    $lines | Set-Content -LiteralPath $LogFile -Encoding UTF8
}
