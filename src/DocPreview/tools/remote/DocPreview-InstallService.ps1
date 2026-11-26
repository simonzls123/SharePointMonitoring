<#
.SYNOPSIS
在**目标机上**把 DocPreview 注册成 Windows 服务并启动（用 tools/Run-OnSharePoint.ps1 投送执行）。

.NOTES
  必须通过计划任务方式运行：WMI 远程起的进程没有建服务的权限，而计划任务的登录令牌有。
#>
[CmdletBinding()]
param(
    [string]$AppDir = 'C:\WebApps\DocPreview',
    [string]$ServiceName = 'DocPreview',
    [string]$LogFile = 'C:\SharePointMonitoring\tools\docpreview-install.log'
)

$ErrorActionPreference = 'Continue'
$lines = New-Object System.Collections.Generic.List[string]
function Say([string]$text) { $lines.Add($text) | Out-Null; Write-Host $text }

$exe = Join-Path $AppDir 'DocPreview.exe'
if (-not (Test-Path $exe)) { Say "!! 找不到 $exe"; Say 'done'; $lines | Set-Content -LiteralPath $LogFile -Encoding UTF8; exit 2 }

Say "== DocPreview 服务安装 $(Get-Date -Format 'HH:mm:ss') =="
$binPath = '"' + $exe + '"'

$query = (& sc.exe query $ServiceName 2>&1 | Out-String)
if ($query -match 'SERVICE_NAME') {
    Say "已存在，更新配置"
    Say ((& sc.exe config $ServiceName binPath= $binPath start= auto 2>&1 | Out-String).Trim())
} else {
    Say "新建服务"
    Say ((& sc.exe create $ServiceName binPath= $binPath start= auto DisplayName= 'DocPreview (Document Gateway)' 2>&1 | Out-String).Trim())
}

Say '-- 重启服务 --'
Say ((& sc.exe stop $ServiceName 2>&1 | Out-String).Trim())
Start-Sleep -Seconds 3
Say ((& sc.exe start $ServiceName 2>&1 | Out-String).Trim())
Start-Sleep -Seconds 5
Say ((& sc.exe query $ServiceName 2>&1 | Out-String).Trim())

$health = 'http://127.0.0.1:5188/health'
Say "-- 健康检查 $health --"
$ok = $false
foreach ($i in 1..20) {
    try {
        $response = Invoke-RestMethod $health -TimeoutSec 4
        Say ($response | ConvertTo-Json -Depth 5 -Compress)
        $ok = $true
        break
    } catch { Start-Sleep -Seconds 3 }
}
if (-not $ok) {
    Say '!! 健康检查未通过，取最近的应用日志：'
    if (Test-Path (Join-Path $AppDir 'logs\stdout.log')) {
        Get-Content (Join-Path $AppDir 'logs\stdout.log') -Tail 40 | ForEach-Object { Say $_ }
    }
    $ev = Get-EventLog -LogName Application -Source 'DocPreview' -Newest 5 -ErrorAction SilentlyContinue
    foreach ($e in $ev) { Say ("[event] " + $e.Message) }
}

Say 'done'
$lines | Set-Content -LiteralPath $LogFile -Encoding UTF8
