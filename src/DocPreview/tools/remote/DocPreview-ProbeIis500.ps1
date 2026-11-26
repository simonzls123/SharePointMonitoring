<#
.SYNOPSIS
判定 /docpreview 的 500.19 到底是"权限读不到配置"还是"配置节冲突"，并抓失败请求跟踪。

.NOTES
  实验顺序：
    A) 把应用池身份临时换成 LocalSystem 再请求 —— 能通过 ⇒ 权限问题（再定位到具体文件）
    B) 仍失败 ⇒ 开 IIS 失败请求跟踪（FREB），重放请求，回读 trace 里的确切模块/节
  最后恢复身份为 ApplicationPoolIdentity（安全默认）。
#>
[CmdletBinding()]
param(
    [string]$SiteName = 'SharePoint - 80',
    [string]$AppName = 'docpreview',
    [string]$AppPoolName = 'DocPreviewPool',
    [string]$LogFile = 'C:\SharePointMonitoring\tools\docpreview-probe500.log'
)

$lines = New-Object System.Collections.Generic.List[string]
function Say([string]$text) { $lines.Add($text) | Out-Null; Write-Host $text }

function Request([string]$path) {
    try {
        $r = Invoke-WebRequest $path -UseBasicParsing -TimeoutSec 30
        return "HTTP $($r.StatusCode) $($r.Content.Substring(0, [Math]::Min(120, $r.Content.Length)))"
    } catch {
        $resp = $_.Exception.Response
        if ($resp) { return "HTTP $([int]$resp.StatusCode)" }
        return "ERR " + $_.Exception.Message
    }
}

try {
    Import-Module WebAdministration -ErrorAction Stop
    Say "== 500 判定实验 $(Get-Date -Format 'HH:mm:ss') =="

    Say ("初始：identity=" + (Get-ItemProperty "IIS:\AppPools\$AppPoolName").processModel.identityType)
    Say ("  请求结果：" + (Request "http://localhost/$AppName/health"))

    Say '-- 实验 A：临时用 LocalSystem 身份 --'
    Set-ItemProperty "IIS:\AppPools\$AppPoolName" processModel.identityType 'LocalSystem'
    Restart-WebAppPool -Name $AppPoolName
    Start-Sleep -Seconds 5
    $asSystem = Request "http://localhost/$AppName/health"
    Say ("  请求结果：" + $asSystem)

    Say '-- 实验 B：失败请求跟踪（FREB）--'
    $appcmd = Join-Path $env:windir 'system32\inetsrv\appcmd.exe'
    $traceDir = 'C:\WebApps\DocPreview\logs\freb'
    New-Item -ItemType Directory -Path $traceDir -Force | Out-Null
    # 打开站点的失败请求跟踪（状态码 500）
    Say ((& $appcmd set config "$SiteName" -section:system.webServer/tracing `
            /traceFailedRequestsLogging.enabled:true `
            "/traceFailedRequestsLogging.directory:$traceDir" `
            /traceFailedRequestsLogging.maxLogFiles:20 `
            /traceFailedRequestsLogging.maxLogFileSizeKB:1024 2>&1 | Out-String).Trim())
    Say ((& $appcmd clear config "$SiteName" -section:system.webServer/tracing/traceFailedRequests 2>&1 | Out-String).Trim())
    Say ((& $appcmd set config "$SiteName" -section:system.webServer/tracing/traceFailedRequests `
            "/+[path='$AppName/*',enabled:true]" `
            "/+[path='$AppName/*',enabled:true].failureDefinitions.statusCodes.add.[value='500']" `
            "/+[path='$AppName/*',enabled:true].traceAreas.[provider='WWW Server',areas='Authentication,Security,Filter,StaticFile,CGI,Compression,Cache,RequestNotifications,Module,FastCGI,WebSocket']" `
            /commit:apphost 2>&1 | Out-String).Trim())

    Say ("  重放：" + (Request "http://localhost/$AppName/health"))
    Start-Sleep -Seconds 3
    $trace = Get-ChildItem $traceDir -Filter '*.xml' -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if ($trace) {
        Say ("  trace 文件：" + $trace.FullName)
        [xml]$t = Get-Content $trace.FullName -Raw
        $t.failedRequest | Out-Null
        $t.SelectNodes('//*[local-name()="Event"]') | Select-Object -Last 25 | ForEach-Object {
            Say ("   [" + $_.Attr('Name') + "] " + ($_.InnerText -replace "`r?`n", ' '))
        }
    } else {
        Say '  没有生成 FREB trace'
    }

    Say '-- 权限核对（谁读不到？）--'
    foreach ($p in @(
        'C:\WebApps\DocPreview\web.config',
        'C:\WebApps\DocPreview',
        'C:\inetpub\wwwroot\wss\VirtualDirectories\80\web.config',
        'C:\inetpub\wwwroot\wss\VirtualDirectories\80',
        'C:\Windows\System32\inetsrv\config\applicationHost.config')) {
        Say "  == $p =="
        if (Test-Path $p) {
            Say ((& icacls.exe $p 2>&1 | Out-String).Trim())
        } else { Say '   (不存在)' }
    }

    Say '-- 恢复身份为 ApplicationPoolIdentity（安全默认）--'
    Set-ItemProperty "IIS:\AppPools\$AppPoolName" processModel.identityType 'ApplicationPoolIdentity'
    Restart-WebAppPool -Name $AppPoolName
    Start-Sleep -Seconds 3
    Say ("  恢复后：" + (Request "http://localhost/$AppName/health"))
} catch {
    Say ("!! 失败：" + $_.Exception.Message)
} finally {
    Say 'done'
    $lines | Set-Content -LiteralPath $LogFile -Encoding UTF8
}
