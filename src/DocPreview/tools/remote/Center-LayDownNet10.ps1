<#
.SYNOPSIS
在目标机重铺归档中心（net10.0 框架依赖版）：备份旧目录 → 新目录 → 保留现场 appsettings → 回收 IIS → 自检。

.DESCRIPTION
  为什么整目录重铺：旧目录是 net8.0 **自包含**发布（117MB 运行时 DLL），
  与新的 net10 框架依赖版混在一起会出现程序集/运行时冲突；重命名旧目录是最干净的做法。
#>
[CmdletBinding()]
param(
    [string]$DropDir = 'C:\SharePointMonitoring\_drop\center-fd',
    [string]$ApiDir = 'C:\SharePointMonitoring\Api',
    [string]$AppPool = 'MonitoringCenterPool',
    [string]$SiteName = 'SharePointMonitoring',
    [int]$CenterPort = 5000,
    [string]$LogFile = 'C:\SharePointMonitoring\tools\center-net10.log'
)

$lines = New-Object System.Collections.Generic.List[string]
function Say([string]$t) { $lines.Add($t) | Out-Null; Write-Host $t }
function Save() { $lines | Set-Content -LiteralPath $LogFile -Encoding UTF8 }
function Probe([string]$url) {
    try { $r = Invoke-WebRequest $url -UseBasicParsing -TimeoutSec 60 -Headers @{ 'X-User' = 'CONTOSO\svc-monitoring' }; return 'HTTP ' + $r.StatusCode + ' ' + $r.Content.Substring(0,[Math]::Min(200,$r.Content.Length)) }
    catch { $resp = $_.Exception.Response; if ($resp) { return 'HTTP ' + [int]$resp.StatusCode }; return 'ERR ' + $_.Exception.Message }
}

try {
    Import-Module WebAdministration -ErrorAction Stop
    Say "== 重铺归档中心（net10 框架依赖）$(Get-Date -Format 'HH:mm:ss') =="
    if (-not (Test-Path $DropDir)) { throw "找不到投放目录 $DropDir" }

    # 1) 备份旧目录（重命名，不动原内容）
    if (Test-Path $ApiDir) {
        $bak = $ApiDir + '_bak_' + (Get-Date -Format 'yyyyMMddHHmmss')
        Rename-Item -LiteralPath $ApiDir -NewName (Split-Path $bak -Leaf)
        Say "旧目录已重命名为 $bak"
        $oldSettings = Join-Path $bak 'appsettings.json'
        $oldWwwroot = Join-Path $bak 'wwwroot'
        $oldLogs = Join-Path $bak 'logs'
    }
    New-Item -ItemType Directory -Path $ApiDir -Force | Out-Null

    # 2) 铺设新版本
    $n = 0
    foreach ($f in Get-ChildItem $DropDir -Recurse -File) {
        $rel = $f.FullName.Substring($DropDir.Length + 1)
        $dst = Join-Path $ApiDir $rel
        $dir = Split-Path $dst -Parent
        if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
        Copy-Item $f.FullName $dst -Force
        $n++
    }
    Say "已铺设 $n 个文件"

    # 3) 保留现场配置/前端/日志
    if ($oldSettings) { Copy-Item $oldSettings (Join-Path $ApiDir 'appsettings.json') -Force; Say '已保留现场 appsettings.json' }
    if ($oldWwwroot -and (Test-Path $oldWwwroot) -and -not (Test-Path (Join-Path $ApiDir 'wwwroot'))) {
        Copy-Item $oldWwwroot (Join-Path $ApiDir 'wwwroot') -Recurse -Force
        Say '已保留现场 wwwroot（前端）'
    }
    if ($oldLogs -and (Test-Path $oldLogs)) { Copy-Item $oldLogs (Join-Path $ApiDir 'logs') -Recurse -Force -ErrorAction SilentlyContinue }
    Save

    # 4) IIS 站点与权限（站点物理路径不变，仍是 ApiDir）
    Set-ItemProperty "IIS:\AppPools\$AppPool" managedRuntimeVersion ''
    Set-ItemProperty "IIS:\AppPools\$AppPool" processModel.identityType 'ApplicationPoolIdentity'
    $identity = "IIS AppPool\$AppPool"
    Say ((& icacls.exe $ApiDir /grant "${identity}:(OI)(CI)(RX)" 2>&1 | Out-String).Trim())
    foreach ($p in 'logs', 'wwwroot') {
        $full = Join-Path $ApiDir $p
        if (-not (Test-Path $full)) { New-Item -ItemType Directory -Path $full -Force | Out-Null }
    }
    Say ((& icacls.exe (Join-Path $ApiDir 'logs') /grant "${identity}:(OI)(CI)(M)" 2>&1 | Out-String).Trim())
    foreach ($p in 'C:\SharePointMonitoring\Archive', 'C:\SharePointMonitoring\sp-root') {
        Say ((& icacls.exe $p /grant "${identity}:(OI)(CI)(M)" 2>&1 | Out-String).Trim())
    }

    if (-not (Get-Website -Name $SiteName -ErrorAction SilentlyContinue)) {
        New-Website -Name $SiteName -PhysicalPath $ApiDir -Port $CenterPort -ApplicationPool $AppPool -Force | Out-Null
        Start-Website -Name $SiteName
    }
    Restart-WebAppPool -Name $AppPool
    Start-Sleep -Seconds 12
    Save

    Say '-- 自检 --'
    foreach ($u in @('/health', '/api/archive/items?status=Archived', '/api/archive/storage-info')) {
        Say ("  http://localhost:$CenterPort$u → " + (Probe "http://localhost:$CenterPort$u"))
    }
    Say '-- ANCM 事件 --'
    Get-WinEvent -FilterHashtable @{ LogName='Application'; StartTime=(Get-Date).AddMinutes(-5) } -ErrorAction SilentlyContinue |
        Where-Object { $_.ProviderName -match 'AspNetCore' } | Select-Object -First 6 |
        ForEach-Object { Say ('  [' + $_.TimeCreated.ToString('HH:mm:ss') + '] ' + ($_.Message -replace "`r?`n", ' ')) }
    $so = Get-ChildItem (Join-Path $ApiDir 'logs\stdout*') -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if ($so) { Say '-- stdout 尾 --'; Get-Content $so.FullName -Tail 20 | ForEach-Object { Say ('  ' + $_) } }
} catch {
    Say ('!! 失败：' + $_.Exception.Message)
} finally {
    Say 'done'
    Save
}
