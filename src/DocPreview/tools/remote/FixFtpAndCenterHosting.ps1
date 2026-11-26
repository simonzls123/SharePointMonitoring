<#
.SYNOPSIS
① 让 FTP 可用（重启 ftpsvc + 放开 SSL 策略，支持普通 FTP 与 FTPS）；
② 修归档中心 IIS 托管：自包含发布改用 out-of-process（ANCM 直接拉起自带运行时的 exe）。
#>
[CmdletBinding()]
param(
    [string]$FtpSite = 'SPMonFTP',
    [int]$FtpPort = 2121,
    [string]$FtpRoot = 'C:\SharePointMonitoring\_ftp',
    [string]$AllowUser = 'CONTOSO\svc-monitoring',
    [string]$CenterSite = 'SharePointMonitoring',
    [string]$AppDir = 'C:\SharePointMonitoring\Api',
    [int]$CenterPort = 5000,
    [string]$LogFile = 'C:\SharePointMonitoring\tools\ftp-center-fix.log'
)

$lines = New-Object System.Collections.Generic.List[string]
function Say([string]$t) { $lines.Add($t) | Out-Null; Write-Host $t }
function Save() { $lines | Set-Content -LiteralPath $LogFile -Encoding UTF8 }
function Run([string]$exe, [string[]]$a) { $o = (& $exe @a 2>&1 | Out-String).Trim(); Say ('$ ' + (Split-Path $exe -Leaf) + ' ' + ($a -join ' ')); Say ('  ' + $o); return $o }
function Probe([string]$url) {
    try { $r = Invoke-WebRequest $url -UseBasicParsing -TimeoutSec 60 -Headers @{ 'X-User' = 'CONTOSO\svc-monitoring' }; return 'HTTP ' + $r.StatusCode + ' ' + $r.Content.Substring(0,[Math]::Min(160,$r.Content.Length)) }
    catch { $resp = $_.Exception.Response; if ($resp) { return 'HTTP ' + [int]$resp.StatusCode } ; return 'ERR ' + $_.Exception.Message }
}

$appcmd = Join-Path $env:windir 'system32\inetsrv\appcmd.exe'
try {
    Say "== 修 FTP + 中心托管 $(Get-Date -Format 'HH:mm:ss') =="
    Import-Module WebAdministration -ErrorAction Stop

    # ---------- FTP ----------
    Say '-- 重启 FTP 服务让新节生效 --'
    Run 'net.exe' @('stop', 'ftpsvc'); Run 'net.exe' @('start', 'ftpsvc')
    Start-Sleep -Seconds 3
    Run $appcmd @('set', 'config', $FtpSite, '-section:system.ftpServer/security/ssl', '/controlChannelPolicy:SslAllow', '/dataChannelPolicy:SslAllow', '/commit:apphost')
    Run $appcmd @('set', 'config', $FtpSite, '-section:system.ftpServer/security/authentication/basicAuthentication', '/enabled:true', '/commit:apphost')
    Run $appcmd @('set', 'config', $FtpSite, '-section:system.ftpServer/security/authentication/anonymousAuthentication', '/enabled:false', '/commit:apphost')
    if (-not (Test-Path $FtpRoot)) { New-Item -ItemType Directory -Path $FtpRoot -Force | Out-Null }
    Start-Website -Name $FtpSite -ErrorAction SilentlyContinue
    Save

    Say '-- FTP 自检（普通 FTP）--'
    'probe' | Set-Content -LiteralPath (Join-Path $FtpRoot 'probe.txt') -Encoding UTF8
    try {
        $req = [System.Net.FtpWebRequest]::Create("ftp://127.0.0.1:$FtpPort/")
        $req.Credentials = New-Object System.Net.NetworkCredential('administrator', 'REPLACE_WITH_SECRET', 'INSIGHT')
        $req.Method = [System.Net.WebRequestMethods+Ftp]::ListDirectory
        $r = $req.GetResponse(); $sr = New-Object IO.StreamReader($r.GetResponseStream())
        Say ('  LIST → ' + ($sr.ReadToEnd() -replace "`r?`n", ' '))
    } catch { Say ('  FTP 自检失败：' + $_.Exception.Message) }

    # ---------- 中心改 out-of-process ----------
    Say '-- 归档中心：in-process → out-of-process（自包含发布的标准做法）--'
    $webConfig = Join-Path $AppDir 'web.config'
    $doc = New-Object System.Xml.XmlDocument
    $doc.Load($webConfig)
    $node = $doc.SelectSingleNode('//aspNetCore')
    if (-not $node) { throw 'web.config 里没有 aspNetCore 节点' }
    Say ('  改前：' + $node.OuterXml)
    $node.SetAttribute('processPath', '.\Monitoring.Api.exe')
    if ($node.GetAttributeNode('arguments')) { $node.RemoveAttribute('arguments') }
    $node.SetAttribute('hostingModel', 'outofprocess')
    $node.SetAttribute('stdoutLogEnabled', 'true')
    $node.SetAttribute('stdoutLogFile', '.\logs\stdout')
    $doc.Save($webConfig)
    Say ('  改后：' + $node.OuterXml)
    Save

    Restart-WebAppPool -Name 'MonitoringCenterPool'
    Start-Sleep -Seconds 12

    Say '-- 中心自检 --'
    foreach ($u in @('/health', '/api/archive/items?status=Archived')) {
        Say ("  http://localhost:$CenterPort$u → " + (Probe "http://localhost:$CenterPort$u"))
    }
    Say '-- ANCM 事件 --'
    Get-WinEvent -FilterHashtable @{ LogName='Application'; StartTime=(Get-Date).AddMinutes(-6) } -ErrorAction SilentlyContinue |
        Where-Object { $_.ProviderName -match 'AspNetCore' } | Select-Object -First 6 |
        ForEach-Object { Say ('  [' + $_.TimeCreated.ToString('HH:mm:ss') + '] ' + ($_.Message -replace "`r?`n", ' ')) }
    $so = Get-ChildItem (Join-Path $AppDir 'logs\stdout*') -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if ($so) { Say '-- stdout 尾 --'; Get-Content $so.FullName -Tail 25 | ForEach-Object { Say ('  ' + $_) } }
} catch {
    Say ('!! 失败：' + $_.Exception.Message)
} finally {
    Save
    Say 'done'
    Save
}
