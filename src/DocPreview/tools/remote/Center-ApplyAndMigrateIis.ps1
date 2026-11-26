<#
.SYNOPSIS
在目标机上一次做完：铺最小增量文件 → 补 DocPreview 配置 → 迁到 IIS → 自检。

.DESCRIPTION
  为什么只铺"最小增量"：本机→目标机上行只有 ~0.7MB/s（下行却有 39MB/s），
  所以不再整目录覆盖，只把真正变化的 Monitoring.Api.dll 与前端 dist 拷进去。
#>
[CmdletBinding()]
param(
    [string]$DropDir = 'C:\SharePointMonitoring\_drop',
    [string]$ApiDir = 'C:\SharePointMonitoring\Api',
    [string]$SiteName = 'SharePointMonitoring',
    [string]$AppPoolName = 'MonitoringCenterPool',
    [int]$Port = 5000,
    [string]$LegacyService = 'SharePointMonitoring.Api',
    [string]$DocPreviewBaseUrl = 'http://192.0.2.3:8080',
    [string]$DocPreviewApiKey = 'REPLACE_WITH_SECRET',
    [string]$CenterPublicBaseUrl = 'http://192.0.2.3:5000',
    [string]$LogFile = 'C:\SharePointMonitoring\tools\center-iis.log'
)

$lines = New-Object System.Collections.Generic.List[string]
function Say([string]$text) { $lines.Add($text) | Out-Null; Write-Host $text }
function Save() { $lines | Set-Content -LiteralPath $LogFile -Encoding UTF8 }

function Probe([string]$url, [string]$user = 'CONTOSO\svc-monitoring') {
    try {
        $r = Invoke-WebRequest $url -UseBasicParsing -TimeoutSec 60 -Headers @{ 'X-User' = $user }
        return "HTTP $($r.StatusCode) " + $r.Content.Substring(0, [Math]::Min(150, $r.Content.Length))
    } catch {
        $resp = $_.Exception.Response
        if ($resp) { return "HTTP $([int]$resp.StatusCode)" }
        return 'ERR ' + $_.Exception.Message
    }
}

try {
    Import-Module WebAdministration -ErrorAction Stop
    Say "== 铺增量 + 迁 IIS $(Get-Date -Format 'HH:mm:ss') =="

    # 1) 铺增量（api 文件 + 前端 dist）
    $apiSrc = Join-Path $DropDir 'center-min-api'
    if (Test-Path $apiSrc) {
        foreach ($f in Get-ChildItem $apiSrc -File) {
            Copy-Item $f.FullName (Join-Path $ApiDir $f.Name) -Force
            Say ("  覆盖 " + $f.Name + " (" + [math]::Round($f.Length / 1KB) + " KB)")
        }
    } else { Say "  （没有 center-min-api，跳过 api 增量）" }

    $webSrc = Join-Path $DropDir 'center-web'
    if (Test-Path $webSrc) {
        $wwwroot = Join-Path $ApiDir 'wwwroot'
        New-Item -ItemType Directory -Path $wwwroot -Force | Out-Null
        $n = 0
        foreach ($f in Get-ChildItem $webSrc -Recurse -File) {
            $rel = $f.FullName.Substring($webSrc.Length + 1)
            $dst = Join-Path $wwwroot $rel
            $dir = Split-Path $dst -Parent
            if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
            Copy-Item $f.FullName $dst -Force
            $n++
        }
        Say "  前端 dist 覆盖 $n 个文件"
    }
    Save

    # 2) 补 DocPreview 配置
    $settingsPath = Join-Path $ApiDir 'appsettings.json'
    $json = Get-Content $settingsPath -Raw -Encoding UTF8 | ConvertFrom-Json
    $section = [pscustomobject]@{
        Enabled = $true; BaseUrl = $DocPreviewBaseUrl; ApiKey = $DocPreviewApiKey
        PublicBaseUrl = $CenterPublicBaseUrl; EditEnabled = $true
        SessionTtlSeconds = 1800; MaxWriteBackBytes = 314572800
    }
    if ($json.PSObject.Properties.Name -contains 'DocPreview') { $json.DocPreview = $section } 
    else { $json | Add-Member -NotePropertyName 'DocPreview' -NotePropertyValue $section }
    # IIS 托管下 Kestrel 的 Urls 无意义
    if ($json.PSObject.Properties.Name -contains 'Urls') { $json.PSObject.Properties.Remove('Urls') }
    ($json | ConvertTo-Json -Depth 12) | Set-Content -LiteralPath $settingsPath -Encoding UTF8
    Say ("DocPreview 配置：" + ($json.DocPreview | ConvertTo-Json -Compress))
    Save

    # 3) 停/删旧 Kestrel 服务，建 IIS 站点
    $svc = Get-Service -Name $LegacyService -ErrorAction SilentlyContinue
    if ($svc) {
        if ($svc.Status -ne 'Stopped') { Stop-Service -Name $LegacyService -Force -ErrorAction SilentlyContinue; Start-Sleep -Seconds 5 }
        Say ((& sc.exe delete $LegacyService 2>&1 | Out-String).Trim())
        Start-Sleep -Seconds 3
    }
    if (-not (Test-Path "IIS:\AppPools\$AppPoolName")) { New-WebAppPool -Name $AppPoolName | Out-Null; Say "已建应用池 $AppPoolName" }
    Set-ItemProperty "IIS:\AppPools\$AppPoolName" managedRuntimeVersion ''
    Set-ItemProperty "IIS:\AppPools\$AppPoolName" processModel.identityType 'ApplicationPoolIdentity'
    Set-ItemProperty "IIS:\AppPools\$AppPoolName" startMode 'AlwaysRunning'

    if (Get-Website -Name $SiteName -ErrorAction SilentlyContinue) {
        Stop-Website -Name $SiteName -ErrorAction SilentlyContinue
        Remove-Website -Name $SiteName
    }
    New-Website -Name $SiteName -PhysicalPath $ApiDir -Port $Port -ApplicationPool $AppPoolName -Force | Out-Null
    Start-Website -Name $SiteName
    Say "站点 $SiteName → http://+:$Port（应用池 $AppPoolName）"

    $sitePath = "IIS:\Sites\$SiteName"
    Set-WebConfigurationProperty -PSPath $sitePath -Filter 'system.webServer/security/authentication/windowsAuthentication' -Name enabled -Value $true
    Set-WebConfigurationProperty -PSPath $sitePath -Filter 'system.webServer/security/authentication/anonymousAuthentication' -Name enabled -Value $true
    Say '认证：Windows=启用，匿名=启用'

    $identity = "IIS AppPool\$AppPoolName"
    foreach ($p in @($ApiDir, 'C:\SharePointMonitoring\Archive', 'C:\SharePointMonitoring\sp-root', (Join-Path $ApiDir 'logs'))) {
        if (-not (Test-Path $p)) { New-Item -ItemType Directory -Path $p -Force | Out-Null }
        $grant = if ($p -eq $ApiDir) { ':(OI)(CI)(RX)' } else { ':(OI)(CI)(M)' }
        Say ((& icacls.exe $p /grant "${identity}$grant" 2>&1 | Out-String).Trim())
    }
    Save

    Restart-WebAppPool -Name $AppPoolName
    Start-Sleep -Seconds 10

    Say '-- 自检 --'
    foreach ($u in @('/health', '/api/archive/items?status=Archived', '/api/archive/storage-info')) {
        Say ("  http://localhost:$Port$u → " + (Probe "http://localhost:$Port$u"))
    }
    Say '-- ANCM 事件 --'
    Get-WinEvent -FilterHashtable @{ LogName='Application'; StartTime=(Get-Date).AddMinutes(-5) } -ErrorAction SilentlyContinue |
        Where-Object { $_.ProviderName -match 'AspNetCore|WAS' } | Select-Object -First 6 |
        ForEach-Object { Say ("  [" + $_.TimeCreated.ToString('HH:mm:ss') + "][" + $_.ProviderName + "] " + ($_.Message -replace "`r?`n", ' ')) }
} catch {
    Say ("!! 失败：" + $_.Exception.Message)
} finally {
    Say 'done'
    Save
}
