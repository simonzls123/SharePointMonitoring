<#
.SYNOPSIS
修子应用的 IIS 配置：移除被锁定节带来的 500.19，并在**应用级**设置请求体上限。

.NOTES
  · 500.19（sc-substatus=19）根因：子应用 web.config 里写了 <security><requestFiltering>，
    该节在 IIS 默认是锁定的（overrideModeDefault=Deny）；
  · 正确做法：web.config 保持最小（handlers + aspNetCore），请求上限用 appcmd 落到
    applicationHost.config 的 <location path="站点/应用"> 里。
#>
[CmdletBinding()]
param(
    [string]$AppDir = 'C:\WebApps\DocPreview',
    [string]$SiteName = 'SharePoint - 80',
    [string]$AppName = 'docpreview',
    [string]$AppPoolName = 'DocPreviewPool',
    [long]$MaxContentLength = 524288000,
    [string]$LogFile = 'C:\SharePointMonitoring\tools\docpreview-fixiis.log'
)

$lines = New-Object System.Collections.Generic.List[string]
function Say([string]$text) { $lines.Add($text) | Out-Null; Write-Host $text }

try {
    Import-Module WebAdministration -ErrorAction Stop
    Say "== 修正 /$AppName 的 IIS 配置 $(Get-Date -Format 'HH:mm:ss') =="

    $webConfig = Join-Path $AppDir 'web.config'
    [xml]$xml = Get-Content $webConfig -Raw -Encoding UTF8
    $sec = $xml.configuration.'system.webServer'.security
    if ($sec) {
        $xml.configuration.'system.webServer'.RemoveChild($sec) | Out-Null
        $xml.Save($webConfig)
        Say '已从 web.config 移除 <security> 节（该节被 IIS 锁定，子应用不能写）'
    } else {
        Say 'web.config 里没有 <security>，跳过'
    }

    $appcmd = Join-Path $env:windir 'system32\inetsrv\appcmd.exe'
    Say "-- 设置应用级请求体上限 $MaxContentLength --"
    $target = "$SiteName/$AppName"
    Say ((& $appcmd set config $target -section:system.webServer/security/requestFiltering "/requestLimits.maxAllowedContentLength:$MaxContentLength" /commit:apphost 2>&1 | Out-String).Trim())

    Say '-- 回收应用池 --'
    Restart-WebAppPool -Name $AppPoolName -ErrorAction SilentlyContinue
    Start-Sleep -Seconds 4

    Say "-- 请求 /$AppName/health --"
    $ok = $false
    foreach ($i in 1..8) {
        try {
            $r = Invoke-WebRequest "http://localhost/$AppName/health" -UseBasicParsing -TimeoutSec 30
            Say ("HTTP " + $r.StatusCode + " " + $r.Content)
            $ok = $true
            break
        } catch {
            $resp = $_.Exception.Response
            Say ("HTTP " + $(if ($resp) { [int]$resp.StatusCode } else { '?' }) + " " + $_.Exception.Message)
            Start-Sleep -Seconds 4
        }
    }

    if (-not $ok) {
        Say '-- stdout 日志尾 --'
        $stdout = Get-ChildItem (Join-Path $AppDir 'logs\stdout*') -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending | Select-Object -First 1
        if ($stdout) { Get-Content $stdout.FullName -Tail 40 | ForEach-Object { Say $_ } } else { Say '（无 stdout 日志）' }
    }
} catch {
    Say ("!! 失败：" + $_.Exception.Message)
} finally {
    Say 'done'
    $lines | Set-Content -LiteralPath $LogFile -Encoding UTF8
}
