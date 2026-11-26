<#
.SYNOPSIS
把归档中心（Monitoring.Api）从 Kestrel Windows 服务**迁到 IIS 站点**，并开启 Windows 认证。

.DESCRIPTION
  用户的直接要求："也换成 IIS 部署"。
  这么做还顺带解决一个真实问题：浏览器打开归档文件时，Kestrel 没有认证处理器 →
  只会反复弹账号密码；IIS 的 Windows 认证（Negotiate/NTLM）能自动带域身份。

  步骤：
    1) 停并删除 Kestrel 的 Windows 服务（释放 5000 端口，避免两个宿主抢同一目录）
    2) 建独立应用池（No Managed Code）+ IIS 站点（沿用 5000 端口，所有既有 URL 不变）
    3) 站点启用 Windows 认证（匿名保留：脚本仍可用 X-User 头调用）
    4) 按最小权限授 NTFS（应用目录 RX；Archive / sp-root / logs 可写）
    5) 去掉 appsettings 里的 Kestrel "Urls"（IIS 下无意义）
    6) 回收并自检 /health 与归档接口
#>
[CmdletBinding()]
param(
    [string]$AppDir = 'C:\SharePointMonitoring\Api',
    [string]$SiteName = 'SharePointMonitoring',
    [string]$AppPoolName = 'MonitoringCenterPool',
    [int]$Port = 5000,
    [string]$LegacyService = 'SharePointMonitoring.Api',
    [string]$ArchiveRoot = 'C:\SharePointMonitoring\Archive',
    [string]$SharePointRoot = 'C:\SharePointMonitoring\sp-root',
    [string]$LogFile = 'C:\SharePointMonitoring\tools\center-iis.log'
)

$lines = New-Object System.Collections.Generic.List[string]
function Say([string]$text) { $lines.Add($text) | Out-Null; Write-Host $text }

function Body([string]$url) {
    try {
        $r = Invoke-WebRequest $url -UseBasicParsing -TimeoutSec 60 -Headers @{ 'X-User' = 'CONTOSO\svc-monitoring' }
        return "HTTP $($r.StatusCode) " + $r.Content.Substring(0, [Math]::Min(160, $r.Content.Length))
    } catch {
        $resp = $_.Exception.Response
        if ($resp) { return "HTTP $([int]$resp.StatusCode)" }
        return "ERR " + $_.Exception.Message
    }
}

try {
    Import-Module WebAdministration -ErrorAction Stop
    Say "== 归档中心迁移到 IIS $(Get-Date -Format 'HH:mm:ss') =="

    # 1) 停/删旧服务
    $svc = Get-Service -Name $LegacyService -ErrorAction SilentlyContinue
    if ($svc) {
        if ($svc.Status -ne 'Stopped') { Stop-Service -Name $LegacyService -Force -ErrorAction SilentlyContinue; Start-Sleep -Seconds 4 }
        Say ("服务 $LegacyService 状态：" + (Get-Service -Name $LegacyService).Status)
        Say ((& sc.exe delete $LegacyService 2>&1 | Out-String).Trim())
        Start-Sleep -Seconds 3
    } else { Say "没有旧的 $LegacyService 服务" }

    # 2) 应用池 + 站点
    if (-not (Test-Path "IIS:\AppPools\$AppPoolName")) { New-WebAppPool -Name $AppPoolName | Out-Null; Say "已建应用池 $AppPoolName" }
    Set-ItemProperty "IIS:\AppPools\$AppPoolName" managedRuntimeVersion ''
    Set-ItemProperty "IIS:\AppPools\$AppPoolName" processModel.identityType 'ApplicationPoolIdentity'
    Set-ItemProperty "IIS:\AppPools\$AppPoolName" startMode 'AlwaysRunning'

    if (Get-Website -Name $SiteName -ErrorAction SilentlyContinue) {
        Stop-Website -Name $SiteName -ErrorAction SilentlyContinue
        Remove-Website -Name $SiteName
        Say "已删除旧站点 $SiteName"
    }
    New-Website -Name $SiteName -PhysicalPath $AppDir -Port $Port -ApplicationPool $AppPoolName -Force | Out-Null
    Start-Website -Name $SiteName
    Say "站点 $SiteName → http://+:$Port（应用池 $AppPoolName，No Managed Code）"

    # 3) Windows 认证（匿名保留，脚本用 X-User 仍可调用）
    $sitePath = "IIS:\Sites\$SiteName"
    Set-WebConfigurationProperty -PSPath $sitePath -Filter 'system.webServer/security/authentication/windowsAuthentication' -Name enabled -Value $true
    Set-WebConfigurationProperty -PSPath $sitePath -Filter 'system.webServer/security/authentication/anonymousAuthentication' -Name enabled -Value $true
    Say '站点认证：Windows=启用，匿名=启用'

    # 4) 最小权限
    $identity = "IIS AppPool\$AppPoolName"
    Say ((& icacls.exe $AppDir /grant "${identity}:(OI)(CI)(RX)" 2>&1 | Out-String).Trim())
    foreach ($p in @($ArchiveRoot, $SharePointRoot, (Join-Path $AppDir 'logs'))) {
        if (-not (Test-Path $p)) { New-Item -ItemType Directory -Path $p -Force | Out-Null }
        Say ((& icacls.exe $p /grant "${identity}:(OI)(CI)(M)" 2>&1 | Out-String).Trim())
    }

    # 5) IIS 下 Kestrel 的 Urls 无意义，去掉避免误解
    $settingsPath = Join-Path $AppDir 'appsettings.json'
    $json = Get-Content $settingsPath -Raw -Encoding UTF8 | ConvertFrom-Json
    if ($json.PSObject.Properties.Name -contains 'Urls') {
        $json.PSObject.Properties.Remove('Urls')
        ($json | ConvertTo-Json -Depth 12) | Set-Content -LiteralPath $settingsPath -Encoding UTF8
        Say '已从 appsettings.json 移除 Kestrel Urls（改由 IIS 绑定）'
    }

    Restart-WebAppPool -Name $AppPoolName
    Start-Sleep -Seconds 8

    Say '-- 自检 --'
    foreach ($u in @("/health", "/api/archive/items?status=Archived", "/api/archive/storage-info")) {
        Say ("  http://localhost:$Port$u → " + (Body "http://localhost:$Port$u"))
    }

    Say '-- ANCM/IIS 事件（最近 5 分钟）--'
    Get-WinEvent -FilterHashtable @{ LogName='Application'; StartTime=(Get-Date).AddMinutes(-5) } -ErrorAction SilentlyContinue |
        Where-Object { $_.ProviderName -match 'AspNetCore|WAS|IIS' } | Select-Object -First 8 |
        ForEach-Object { Say ("  [" + $_.TimeCreated.ToString('HH:mm:ss') + "][" + $_.ProviderName + "] " + ($_.Message -replace "`r?`n", ' ')) }

    Say '-- stdout 日志尾（如有）--'
    $so = Get-ChildItem (Join-Path $AppDir 'logs\stdout*') -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if ($so) { Get-Content $so.FullName -Tail 20 | ForEach-Object { Say ("  " + $_) } } else { Say '  （无）' }
} catch {
    Say ("!! 失败：" + $_.Exception.Message)
} finally {
    Say 'done'
    $lines | Set-Content -LiteralPath $LogFile -Encoding UTF8
}
