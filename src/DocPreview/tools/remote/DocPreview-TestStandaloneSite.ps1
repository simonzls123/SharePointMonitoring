<#
.SYNOPSIS
① 读出 IIS 子状态码；② 用同一个物理目录建一个**独立 IIS Site**（PRD §13.4 的推荐生产形态）验证应用本身。
#>
[CmdletBinding()]
param(
    [string]$AppDir = 'C:\WebApps\DocPreview',
    [string]$AppPoolName = 'DocPreviewPool',
    [string]$SiteName = 'DocPreview',
    [int]$Port = 8080,
    [string]$LogFile = 'C:\SharePointMonitoring\tools\docpreview-standalone.log'
)

$lines = New-Object System.Collections.Generic.List[string]
function Say([string]$text) { $lines.Add($text) | Out-Null; Write-Host $text }

function Request([string]$path) {
    try {
        $r = Invoke-WebRequest $path -UseBasicParsing -TimeoutSec 60
        return "HTTP $($r.StatusCode) " + $r.Content.Substring(0, [Math]::Min(300, $r.Content.Length))
    } catch {
        $resp = $_.Exception.Response
        if ($resp) { return "HTTP $([int]$resp.StatusCode)" }
        return "ERR " + $_.Exception.Message
    }
}

try {
    Import-Module WebAdministration -ErrorAction Stop
    Say "== 独立站点验证 + 子状态码 $(Get-Date -Format 'HH:mm:ss') =="

    Say '-- /docpreview 最近的 IIS 日志（看 sc-substatus）--'
    $log = Get-ChildItem 'C:\inetpub\logs\LogFiles\W3SVC*\*.log' -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if ($log) { Get-Content $log.FullName -Tail 6 | Where-Object { $_ -match 'docpreview' -or $_ -match '^#' } | ForEach-Object { Say ("  " + $_) } }

    Say '-- 父站点 web.config 当前 ACL --'
    Say ((& icacls.exe 'C:\inetpub\wwwroot\wss\VirtualDirectories\80\web.config' 2>&1 | Out-String).Trim())

    Say "-- 建独立站点 $SiteName (: $Port) --"
    if (Get-Website -Name $SiteName -ErrorAction SilentlyContinue) {
        Remove-Website -Name $SiteName
        Say '  已删除旧站点'
    }
    New-Website -Name $SiteName -PhysicalPath $AppDir -Port $Port -ApplicationPool $AppPoolName -Force | Out-Null
    Start-Website -Name $SiteName -ErrorAction SilentlyContinue
    Start-Sleep -Seconds 5

    foreach ($path in @("/health", "/", "/viewer.html")) {
        Say ("  请求 http://localhost:$Port$path → " + (Request "http://localhost:$Port$path"))
    }

    Say '-- 若失败，看 stdout 日志 --'
    $stdout = Get-ChildItem (Join-Path $AppDir 'logs\stdout*') -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if ($stdout) { Get-Content $stdout.FullName -Tail 30 | ForEach-Object { Say ("  " + $_) } } else { Say '  （无 stdout 日志）' }
} catch {
    Say ("!! 失败：" + $_.Exception.Message)
} finally {
    Say 'done'
    $lines | Set-Content -LiteralPath $LogFile -Encoding UTF8
}
