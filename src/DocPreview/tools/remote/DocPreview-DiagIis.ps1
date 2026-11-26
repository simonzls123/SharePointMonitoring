<#
.SYNOPSIS
诊断 /docpreview 子应用 500：打开 stdout 日志 → 回收应用池 → 请求 → 回读日志与事件。
#>
[CmdletBinding()]
param(
    [string]$AppDir = 'C:\WebApps\DocPreview',
    [string]$AppName = 'docpreview',
    [string]$AppPoolName = 'DocPreviewPool',
    [string]$LogFile = 'C:\SharePointMonitoring\tools\docpreview-diag.log',
    [switch]$KeepStdoutOff
)

$lines = New-Object System.Collections.Generic.List[string]
function Say([string]$text) { $lines.Add($text) | Out-Null; Write-Host $text }

try {
    Import-Module WebAdministration -ErrorAction Stop
    Say "== DocPreview IIS 诊断 $(Get-Date -Format 'HH:mm:ss') =="

    # 1) 打开 stdout 日志
    $webConfig = Join-Path $AppDir 'web.config'
    [xml]$xml = Get-Content $webConfig -Raw -Encoding UTF8
    $node = $xml.configuration.'system.webServer'.aspNetCore
    if ($node) {
        Say ("当前 web.config: processPath={0} hostingModel={1} stdoutLogEnabled={2}" -f $node.processPath, $node.hostingModel, $node.stdoutLogEnabled)
        if (-not $KeepStdoutOff) {
            $node.stdoutLogEnabled = 'true'
            $node.stdoutLogFile = '.\logs\stdout'
            $xml.Save($webConfig)
            Say '已把 stdoutLogEnabled 改为 true'
        }
    } else {
        Say '!! web.config 里没有 aspNetCore 节点'
    }

    # 日志目录必须让应用池身份可写
    $logDir = Join-Path $AppDir 'logs'
    New-Item -ItemType Directory -Path $logDir -Force | Out-Null
    Say ((& icacls.exe $logDir /grant "IIS AppPool\${AppPoolName}:(OI)(CI)(M)" 2>&1 | Out-String).Trim())

    # 2) 回收应用池，重放请求
    Restart-WebAppPool -Name $AppPoolName -ErrorAction SilentlyContinue
    Start-Sleep -Seconds 4
    Say '-- 请求 /docpreview/health --'
    foreach ($i in 1..3) {
        try {
            $r = Invoke-WebRequest 'http://localhost/docpreview/health' -UseBasicParsing -TimeoutSec 30
            Say ("HTTP " + $r.StatusCode + " " + $r.Content)
            break
        } catch {
            $resp = $_.Exception.Response
            Say ("HTTP " + $(if ($resp) { [int]$resp.StatusCode } else { '?' }) + " " + $_.Exception.Message)
            Start-Sleep -Seconds 3
        }
    }

    # 3) 抓 stdout 日志
    Start-Sleep -Seconds 2
    Say '-- stdout 日志（最后 60 行）--'
    $stdout = Get-ChildItem (Join-Path $logDir 'stdout*') -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if ($stdout) {
        Say ("文件：" + $stdout.FullName + "（" + $stdout.Length + " 字节）")
        Get-Content $stdout.FullName -Tail 60 | ForEach-Object { Say $_ }
    } else {
        Say '（没有 stdout 日志文件 —— 说明请求可能没到 ASP.NET Core，或被 IIS 拦在更前面）'
    }

    # 4) IIS 请求日志（最近失败）
    Say '-- IIS 日志目录中最新文件尾部 --'
    $iisLogs = Get-ChildItem 'C:\inetpub\logs\LogFiles\W3SVC*\*.log' -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if ($iisLogs) {
        Say ("文件：" + $iisLogs.FullName)
        Get-Content $iisLogs.FullName -Tail 15 | ForEach-Object { Say $_ }
    }

    # 5) HTTPERR（IIS 500 常在这里有线索）
    $httperr = 'C:\Windows\System32\LogFiles\HTTPERR'
    if (Test-Path $httperr) {
        $latest = Get-ChildItem "$httperr\*.log" -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending | Select-Object -First 1
        if ($latest) { Say "-- HTTPERR " + $latest.Name + " --"; Get-Content $latest.FullName -Tail 15 | ForEach-Object { Say $_ } }
    }

    # 6) 应用池身份与目录权限核对
    Say '-- 关键事实核对 --'
    Say ("DocPreview.exe 存在：" + (Test-Path (Join-Path $AppDir 'DocPreview.exe')))
    Say ("appsettings.json 存在：" + (Test-Path (Join-Path $AppDir 'appsettings.json')))
    Say ("wwwroot\viewer.html 存在：" + (Test-Path (Join-Path $AppDir 'wwwroot\viewer.html')))
    Say ("AppPool 状态：" + (Get-ItemProperty "IIS:\AppPools\$AppPoolName" -ErrorAction SilentlyContinue).State)
    Say ("子应用 applicationPool：" + (Get-ItemProperty "IIS:\Sites\SharePoint - 80\$AppName" -ErrorAction SilentlyContinue).applicationPool)
    Say ("文件级拒绝/继承：")
    Say ((& icacls.exe $AppDir 2>&1 | Out-String).Trim())
} catch {
    Say ("!! 诊断失败：" + $_.Exception.Message)
} finally {
    Say 'done'
    $lines | Set-Content -LiteralPath $LogFile -Encoding UTF8
}
