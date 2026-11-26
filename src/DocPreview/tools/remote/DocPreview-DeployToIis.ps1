<#
.SYNOPSIS
按 PRD §13/§14 把 DocPreview 部署成 **SharePoint IIS 站点下的子应用 /docpreview**（独立 AppPool、独立物理目录）。

.NOTES
  · 必须是 IIS Application，不是普通 Virtual Directory；
  · AppPool 必须与 SharePoint 分离，且 None 托管（No Managed Code）；
  · 物理目录 C:\WebApps\DocPreview，绝不放进 SharePoint 的 VirtualDirectories / 16 HIVE / _layouts。
#>
[CmdletBinding()]
param(
    [string]$AppDir = 'C:\WebApps\DocPreview',
    [string]$AppName = 'docpreview',
    [string]$AppPoolName = 'DocPreviewPool',
    [string]$SiteName = '',          # 留空则自动挑选 SharePoint 站点（物理路径含 VirtualDirectories 的站点）
    [string]$LogFile = 'C:\SharePointMonitoring\tools\docpreview-iis.log'
)

$lines = New-Object System.Collections.Generic.List[string]
function Say([string]$text) { $lines.Add($text) | Out-Null; Write-Host $text }

try {
    Say "== DocPreview → IIS 子应用部署 $(Get-Date -Format 'HH:mm:ss') =="
    Import-Module WebAdministration -ErrorAction Stop

    if (-not $SiteName) {
        # 依次尝试：① 标准名 "SharePoint - 80" ② 监听 80 的 SharePoint 站点 ③ 任何 SharePoint 站点
        $candidates = Get-WebSite
        $sp = $candidates | Where-Object { $_.Name -eq 'SharePoint - 80' } | Select-Object -First 1
        if (-not $sp) {
            $sp = $candidates | Where-Object {
                $_.Name -like 'SharePoint*' -and
                ($_.Bindings.Collection | Where-Object { $_.bindingInformation -match ':80:' })
            } | Select-Object -First 1
        }
        if (-not $sp) { $sp = $candidates | Where-Object { $_.Name -like 'SharePoint*' -and $_.Name -notlike '*Central Admin*' } | Select-Object -First 1 }
        if (-not $sp) { throw '找不到 SharePoint IIS 站点' }
        $SiteName = $sp.Name
    }
    Say "目标站点：$SiteName"

    # 0) 同一物理目录只能有一个宿主：若之前用 Windows 服务跑过 Kestrel，这里停掉，避免两个进程抢 cache/temp/Profile
    $legacyService = Get-Service -Name 'DocPreview' -ErrorAction SilentlyContinue
    if ($legacyService -and $legacyService.Status -ne 'Stopped') {
        Say '检测到旧的 DocPreview Windows 服务在跑（Kestrel 独占端口），先停止以免与 IIS 争用同一目录'
        Stop-Service -Name 'DocPreview' -Force -ErrorAction SilentlyContinue
        Start-Sleep -Seconds 3
        Say ("  DocPreview 服务状态：" + (Get-Service -Name 'DocPreview').Status)
    }

    # 1) 独立 AppPool：None 托管 + ApplicationPoolIdentity
    if (-not (Test-Path "IIS:\AppPools\$AppPoolName")) {
        New-WebAppPool -Name $AppPoolName | Out-Null
        Say "已创建应用池 $AppPoolName"
    } else {
        Say "应用池 $AppPoolName 已存在"
    }
    Set-ItemProperty "IIS:\AppPools\$AppPoolName" managedRuntimeVersion ''
    Set-ItemProperty "IIS:\AppPools\$AppPoolName" processModel.identityType 'ApplicationPoolIdentity'
    Set-ItemProperty "IIS:\AppPools\$AppPoolName" startMode 'AlwaysRunning'
    Say ("  托管模式=" + (Get-ItemProperty "IIS:\AppPools\$AppPoolName" managedRuntimeVersion) + "（空=No Managed Code） 身份=" +
         (Get-ItemProperty "IIS:\AppPools\$AppPoolName" processModel.identityType))

    # 2) 最小 NTFS 权限（PRD §13.6）：根目录 RX，cache/temp/logs 单独给 M
    $identity = "IIS AppPool\$AppPoolName"
    Say '-- 设置 NTFS 权限 --'
    Say ((& icacls.exe $AppDir /grant "${identity}:(OI)(CI)(RX)" 2>&1 | Out-String).Trim())
    foreach ($writable in 'cache', 'temp', 'logs') {
        $path = Join-Path $AppDir $writable
        if (-not (Test-Path $path)) { New-Item -ItemType Directory -Path $path -Force | Out-Null }
        Say ((& icacls.exe $path /grant "${identity}:(OI)(CI)(M)" 2>&1 | Out-String).Trim())
    }
    $runtime = Join-Path $AppDir 'runtime'
    if (Test-Path $runtime) {
        Say ((& icacls.exe $runtime /grant "${identity}:(OI)(CI)(RX)" 2>&1 | Out-String).Trim())
    }

    # 3) 建子应用
    $existing = Get-WebApplication -Site $SiteName -Name $AppName -ErrorAction SilentlyContinue
    if ($existing) {
        Say "子应用 /$AppName 已存在，更新物理路径与应用池"
        Set-ItemProperty "IIS:\Sites\$SiteName\$AppName" physicalPath $AppDir
        Set-ItemProperty "IIS:\Sites\$SiteName\$AppName" applicationPool $AppPoolName
    } else {
        New-WebApplication -Site $SiteName -Name $AppName -PhysicalPath $AppDir -ApplicationPool $AppPoolName | Out-Null
        Say "已创建子应用 /$AppName → $AppDir（应用池 $AppPoolName）"
    }

    # 4) 应用池重启 + 回收，确保新配置生效
    Restart-WebAppPool -Name $AppPoolName -ErrorAction SilentlyContinue
    Start-Sleep -Seconds 3

    Say '-- 站点/子应用列表 --'
    Get-WebApplication | ForEach-Object { Say ("  应用 {0}{1} → {2} [{3}]" -f $_.Site, $_.Path, $_.PhysicalPath, $_.applicationPool) }

    # 5) 自检：/docpreview/health
    $site = Get-WebSite -Name $SiteName
    $port = ($site.Bindings.Collection | Where-Object { $_.protocol -eq 'http' } | Select-Object -First 1).bindingInformation
    $hostHeader = ($port -split ':')[2]
    $probeHost = if ($hostHeader -and $hostHeader -ne '*') { $hostHeader } else { 'localhost' }
    $url = "http://$probeHost/docpreview/health"
    Say "-- 自检 $url --"
    $ok = $false
    foreach ($i in 1..12) {
        try {
            $health = Invoke-RestMethod $url -TimeoutSec 8
            Say ($health | ConvertTo-Json -Depth 5 -Compress)
            $ok = $true
            break
        } catch {
            Say ("  第 $i 次失败：" + $_.Exception.Message)
            Start-Sleep -Seconds 5
        }
    }
    if (-not $ok) {
        Say '!! /docpreview/health 未通过，抓最近日志：'
        $stdout = Join-Path $AppDir 'logs\stdout*.log'
        Get-ChildItem $stdout -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending |
            Select-Object -First 1 | ForEach-Object { Get-Content $_.FullName -Tail 40 | ForEach-Object { Say $_ } }
        Say '-- IIS 失败请求跟踪（最近事件）--'
        Get-EventLog -LogName Application -Newest 10 -ErrorAction SilentlyContinue |
            Where-Object { $_.Source -match 'IIS|WAS|ASP' } | ForEach-Object { Say ("[" + $_.Source + "] " + $_.Message.Substring(0, [Math]::Min(300, $_.Message.Length))) }
    }
} catch {
    Say ("!! 失败：" + $_.Exception.Message)
} finally {
    Say 'done'
    $lines | Set-Content -LiteralPath $LogFile -Encoding UTF8
}
