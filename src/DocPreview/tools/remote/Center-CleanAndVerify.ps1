<#
.SYNOPSIS
按"新发布清单"精确清理归档中心目录里的旧运行时文件，铺新版，验 IIS。

.DESCRIPTION
  根因：Api 目录里残留了旧**自包含**发布的 hostfxr.dll / coreclr.dll 等，
  框架依赖的 apphost 看到 hostfxr.dll 就把应用目录当运行时根 → "No frameworks were found"。
  做法：以投放目录 center-fd2 的文件清单为准，删掉目录里不在清单上的文件（保留配置/前端/日志），再铺新版。
#>
[CmdletBinding()]
param(
    [string]$DropDir = 'C:\SharePointMonitoring\_drop\center-fd2',
    [string]$ApiDir = 'C:\SharePointMonitoring\Api',
    [string]$AppPool = 'MonitoringCenterPool',
    [string]$SiteName = 'SharePointMonitoring',
    [int]$CenterPort = 5000,
    [string]$LogFile = 'C:\SharePointMonitoring\tools\center-clean.log'
)

$lines = New-Object System.Collections.Generic.List[string]
function Say([string]$t) { $lines.Add($t) | Out-Null; Write-Host $t }
function Save() { $lines | Set-Content -LiteralPath $LogFile -Encoding UTF8 }
function Probe([string]$url) {
    try { $r = Invoke-WebRequest $url -UseBasicParsing -TimeoutSec 30 -Headers @{ 'X-User' = 'CONTOSO\svc-monitoring' }; return 'HTTP ' + $r.StatusCode + ' ' + $r.Content.Substring(0,[Math]::Min(200,$r.Content.Length)) }
    catch { $resp = $_.Exception.Response; if ($resp) { return 'HTTP ' + [int]$resp.StatusCode }; return 'ERR ' + $_.Exception.Message }
}

try {
    Import-Module WebAdministration -ErrorAction Stop
    Say "== 精确清理 + 铺新版 $(Get-Date -Format 'HH:mm:ss') =="
    if (-not (Test-Path $DropDir)) { throw "找不到 $DropDir" }

    # 关键：先把站点与应用程序池停掉，否则 w3wp 锁着 hostfxr.dll 等文件，Remove-Item 会静默失败
    Stop-Website -Name $SiteName -ErrorAction SilentlyContinue
    Stop-WebAppPool -Name $AppPool -ErrorAction SilentlyContinue
    Start-Sleep -Seconds 5
    Say '已停站点与应用池（释放文件占用）'

    $keep = @{}
    foreach ($f in Get-ChildItem $DropDir -Recurse -File) {
        $keep[$f.FullName.Substring($DropDir.Length + 1)] = $true
    }
    Say ("新发布清单：{0} 个文件" -f $keep.Count)

    $protected = @('appsettings.json', 'appsettings.Development.json', 'appsettings.Local.json', 'web.config')
    $removed = 0
    foreach ($f in Get-ChildItem $ApiDir -Recurse -File) {
        $rel = $f.FullName.Substring($ApiDir.Length + 1)
        if ($rel -like 'wwwroot\*' -or $rel -like 'logs\*' -or $rel -like '.installers\*') { continue }
        if ($protected -contains $rel) { continue }
        if ($keep.ContainsKey($rel)) { continue }
        try { Remove-Item -LiteralPath $f.FullName -Force -ErrorAction Stop; $removed++ }
        catch { Say ('  ！删除失败（被占用？）：' + $rel) }
    }
    Say ("删除旧的/多余的运行时文件 {0} 个（含 hostfxr/coreclr 等残留）" -f $removed)

    $n = 0
    foreach ($f in Get-ChildItem $DropDir -Recurse -File) {
        $rel = $f.FullName.Substring($DropDir.Length + 1)
        if ($protected -contains $rel) { continue }
        $dst = Join-Path $ApiDir $rel
        $dir = Split-Path $dst -Parent
        if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
        Copy-Item $f.FullName $dst -Force
        $n++
    }
    Say ("铺入新文件 {0} 个" -f $n)
    Say ('hostfxr.dll 仍在？' + (Test-Path (Join-Path $ApiDir 'hostfxr.dll')))
    Save

    $identity = "IIS AppPool\$AppPool"
    Say ((& icacls.exe $ApiDir /grant "${identity}:(OI)(CI)(RX)" 2>&1 | Out-String).Trim())
    Start-WebAppPool -Name $AppPool -ErrorAction SilentlyContinue
    Start-Website -Name $SiteName
    Restart-WebAppPool -Name $AppPool
    Start-Sleep -Seconds 15

    Say '-- 自检 --'
    foreach ($u in @('/health', '/api/archive/items?status=Archived', '/api/archive/storage-info')) {
        Say ("  http://localhost:$CenterPort$u → " + (Probe "http://localhost:$CenterPort$u"))
    }
    Say '-- ANCM 事件（最近 4 分钟）--'
    Get-WinEvent -FilterHashtable @{ LogName='Application'; ProviderName='IIS AspNetCore Module V2'; StartTime=(Get-Date).AddMinutes(-4) } -ErrorAction SilentlyContinue |
        Select-Object -First 5 | ForEach-Object { Say ('  [' + $_.TimeCreated.ToString('HH:mm:ss') + '] ' + ($_.Message -replace "`r?`n", ' ')) }
} catch { Say ('!! ' + $_.Exception.Message) } finally { Say 'done'; Save }
