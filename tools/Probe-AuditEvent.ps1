<#
.SYNOPSIS
在指定文档库造一条审计事件（建文件 → 删除），用于验证"审计时间/上报链路"是否正常。

.DESCRIPTION
用途（2026-09-22）：验证 SPAuditEntry.Occurred 的时区换算修复——
修复前入库时间会整体提前 8 小时（本地 17:30 的事件记成 01:30 UTC）。
本脚本在**本地当前时间**造事件并打印时间，随后由调用方去中心库比对 occurred_utc。
#>
[CmdletBinding()]
param(
    [string]$SiteUrl = 'http://win-0hcos5to4j1/sites/ArchTest01',
    [string]$LibraryRel = '/sites/ArchTest01/Shared Documents',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\probe-audit-event.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    Write-Host $m
    try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { }
}
try { Set-Content -LiteralPath $LogPath -Value ("# probe audit event " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8 } catch { }
W ('本机时间(本地) = ' + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'))
W ('本机时间(UTC)  = ' + (Get-Date).ToUniversalTime().ToString('yyyy-MM-dd HH:mm:ss'))
W ('时区 = ' + (Get-TimeZone).Id)

$site = $null; $web = $null
try {
    Add-PSSnapin Microsoft.SharePoint.PowerShell -ErrorAction SilentlyContinue
    $site = New-Object Microsoft.SharePoint.SPSite($SiteUrl)
    $web = $site.OpenWeb()
    $name = 'audit-probe-' + (Get-Date -Format 'HHmmss') + '.txt'
    $url = ($LibraryRel.TrimEnd('/') + '/' + $name)
    $bytes = [Text.Encoding]::UTF8.GetBytes('audit probe ' + (Get-Date).ToString('o'))
    [void]$web.Files.Add($url, $bytes, $true)
    W ('已创建 ' + $url)
    Start-Sleep -Seconds 2
    $f = $web.GetFile($url)
    if ($f.Exists) { $f.Delete(); W ('已删除 ' + $url) } else { W '文件不存在（未创建成功）' }
} catch {
    W ('异常: ' + $_.Exception.Message)
    W ('  行 ' + $_.InvocationInfo.ScriptLineNumber)
} finally {
    if ($web) { try { $web.Dispose() } catch { } }
    if ($site) { try { $site.Dispose() } catch { } }
}
W ('完成时间(UTC) = ' + (Get-Date).ToUniversalTime().ToString('yyyy-MM-dd HH:mm:ss'))
W 'probe-audit-event-done'
