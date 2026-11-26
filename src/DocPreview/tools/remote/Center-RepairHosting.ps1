<#
.SYNOPSIS
修复归档中心（SharePointMonitoring 站点）起不来 / 一律 HTTP 500 的托管配置。

.DESCRIPTION
现场事实（2026-09-20 23:59 之后）：服务器上一批脚本把站点 web.config 切成
  hostingModel="outofprocess"
而该站点的 IIS Windows 认证是开着的 —— ANCM 会把"IIS 直接支持 Windows 认证"这个事实告诉 Kestrel，
于是 Microsoft.AspNetCore.Authentication.Negotiate 直接抛：
  The Negotiate Authentication handler cannot be used on a server that directly supports Windows Authentication.
→ 应用启动即崩 → 所有请求 500（HTML: An error occurred while starting the application）。

可用配置（backup 里的原始形态）：hostingModel="inprocess"。
in-process 时进程名是 w3wp，程序里会跳过 AddNegotiate（见 Program.cs），认证交给 IIS 自己完成。

本脚本：备份 web.config → 改回 inprocess → 确保站点 windowsAuthentication=true / anonymous=false
        → 回收 MonitoringCenterPool → 轮询 /health → 打印结果与（失败时的）stdout 尾部。
#>
[CmdletBinding()]
param(
    [string]$SiteName = 'SharePointMonitoring',
    [string]$AppPool = 'MonitoringCenterPool',
    [string]$WebConfig = 'C:\SharePointMonitoring\Api\web.config',
    [string]$HealthUrl = 'http://127.0.0.1:5000/health',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\center-repair.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}

$appcmd = Join-Path $env:SystemRoot 'System32\inetsrv\appcmd.exe'

W '=== 1. 改回 in-process 托管 ==='
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
Copy-Item -LiteralPath $WebConfig -Destination ($WebConfig + '.before-repair-' + $stamp) -Force
$text = Get-Content -LiteralPath $WebConfig -Raw
W ('原 hostingModel: ' + ([regex]::Match($text, 'hostingModel="([^"]+)"').Groups[1].Value))
$new = [regex]::Replace($text, 'hostingModel="[^"]+"', 'hostingModel="inprocess"')
[System.IO.File]::WriteAllText($WebConfig, $new, (New-Object System.Text.UTF8Encoding($false)))
W ('新 hostingModel: ' + ([regex]::Match((Get-Content -LiteralPath $WebConfig -Raw), 'hostingModel="([^"]+)"').Groups[1].Value))

W '=== 2. 站点认证设置 ==='
foreach ($line in @(
        'set config {0} /section:system.webServer/security/authentication/windowsAuthentication /enabled:true /commit:apphost',
        'set config {0} /section:system.webServer/security/authentication/anonymousAuthentication /enabled:false /commit:apphost')) {
    $cmd = $line -f $SiteName
    $out = & $appcmd $cmd.Split(' ') 2>&1
    W ("  appcmd $cmd -> " + (($out | Out-String).Trim()))
}
foreach ($sec in @('windowsAuthentication', 'anonymousAuthentication')) {
    $out = & $appcmd list config $SiteName /section:system.webServer/security/authentication/$sec 2>&1
    W ("  $sec => " + (($out | Out-String) -replace '\s+', ' ').Trim())
}

W '=== 3. 回收应用池 ==='
try { Import-Module WebAdministration -ErrorAction Stop; Restart-WebAppPool -Name $AppPool -ErrorAction Stop; W ("recycled " + $AppPool) }
catch { W ('应用池回收失败：' + $_.Exception.Message) }

W '=== 4. 健康检查 ==='
$ok = $false
for ($i = 1; $i -le 20; $i++) {
    Start-Sleep -Seconds 3
    try {
        $r = Invoke-WebRequest -Uri $HealthUrl -UseBasicParsing -TimeoutSec 8
        W ("  [$i] HTTP " + $r.StatusCode + ' ' + ($r.Content -replace '\s+', ' ').Substring(0, [Math]::Min(160, $r.Content.Length)))
        if ($r.StatusCode -eq 200) { $ok = $true; break }
    } catch { W ("  [$i] " + $_.Exception.Message) }
}
W ('health ok: ' + $ok)
if (-not $ok) {
    $latest = Get-ChildItem 'C:\SharePointMonitoring\Api\logs\stdout_*.log' -File | Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if ($latest) { W ('--- ' + $latest.Name + ' 尾部 ---'); Get-Content $latest.FullName -Tail 25 | ForEach-Object { W ('  ' + $_) } }
}
W 'center-repair-done'
