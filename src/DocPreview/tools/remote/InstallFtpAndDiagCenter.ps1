<#
.SYNOPSIS
① 正确安装 IIS FTP 角色服务；② 抓归档中心 IIS 站点的 500 真因。
#>
[CmdletBinding()]
param(
    [string]$FtpRoot = 'C:\SharePointMonitoring\_ftp',
    [int]$FtpPort = 2121,
    [string]$FtpSite = 'SPMonFTP',
    [string]$AllowUser = 'CONTOSO\svc-monitoring',
    [string]$CenterSite = 'SharePointMonitoring',
    [int]$CenterPort = 5000,
    [string]$LogFile = 'C:\SharePointMonitoring\tools\ftp-and-diag.log'
)

$lines = New-Object System.Collections.Generic.List[string]
function Say([string]$t) { $lines.Add($t) | Out-Null; Write-Host $t }
function Save() { $lines | Set-Content -LiteralPath $LogFile -Encoding UTF8 }
function Run([string]$exe, [string[]]$a) { $o = (& $exe @a 2>&1 | Out-String).Trim(); Say ('$ ' + (Split-Path $exe -Leaf) + ' ' + ($a -join ' ')); Say ('  ' + $o); return $o }
function Body([string]$url) {
    $req = [System.Net.HttpWebRequest]::Create($url); $req.Timeout = 30000
    $req.Headers.Add('X-User', 'CONTOSO\svc-monitoring')
    try { $r = $req.GetResponse(); $sr = New-Object IO.StreamReader($r.GetResponseStream()); return 'HTTP ' + [int]$r.StatusCode + ' ' + $sr.ReadToEnd().Substring(0,200) }
    catch [System.Net.WebException] {
        $resp = $_.Exception.Response
        if (-not $resp) { return 'ERR ' + $_.Exception.Message }
        $sr = New-Object IO.StreamReader($resp.GetResponseStream())
        $text = [regex]::Replace($sr.ReadToEnd(), '<[^>]+>', ' '); $text = [regex]::Replace($text, '\s{2,}', ' | ')
        return 'HTTP ' + [int]$resp.StatusCode + ' :: ' + $text.Trim().Substring(0, [Math]::Min(500, $text.Trim().Length))
    }
}

$appcmd = Join-Path $env:windir 'system32\inetsrv\appcmd.exe'
try {
    Say "== 装 FTP + 诊断中心 $(Get-Date -Format 'HH:mm:ss') =="
    Say ((Install-WindowsFeature Web-Ftp-Server -IncludeManagementTools 2>&1 | Out-String).Trim())
    Save
    Import-Module WebAdministration -ErrorAction Stop

    if (-not (Test-Path $FtpRoot)) { New-Item -ItemType Directory -Path $FtpRoot -Force | Out-Null }
    if (-not (Get-Website -Name $FtpSite -ErrorAction SilentlyContinue)) {
        Run $appcmd @('add', 'site', ('/name:' + $FtpSite), ('/bindings:ftp/*:' + $FtpPort + ':'), ('/physicalPath:' + $FtpRoot))
    }
    Run $appcmd @('set', 'config', $FtpSite, '-section:system.ftpServer/security/authentication/basicAuthentication', '/enabled:true', '/commit:apphost')
    Run $appcmd @('set', 'config', $FtpSite, '-section:system.ftpServer/security/authentication/anonymousAuthentication', '/enabled:false', '/commit:apphost')
    Run $appcmd @('set', 'config', $FtpSite, '-section:system.ftpServer/security/ssl', '/controlChannelPolicy:SslAllow', '/dataChannelPolicy:SslAllow', '/commit:apphost')
    $auth = (& $appcmd list config $FtpSite -section:system.ftpServer/security/authorization 2>&1 | Out-String)
    if ($auth -notmatch [regex]::Escape($AllowUser)) {
        Run $appcmd @('set', 'config', $FtpSite, '-section:system.ftpServer/security/authorization', ('/+"[accessType=''Allow'',users=''' + $AllowUser + ''',permissions=''Read,Write'']"'), '/commit:apphost')
    } else { Say 'FTP 授权已存在' }
    Say ((& icacls.exe $FtpRoot /grant "${AllowUser}:(OI)(CI)(M)" 2>&1 | Out-String).Trim())
    Start-Website -Name $FtpSite -ErrorAction SilentlyContinue
    Save

    Say '-- FTP 自检 --'
    'probe' | Set-Content -LiteralPath (Join-Path $FtpRoot 'probe.txt') -Encoding UTF8
    try {
        $req = [System.Net.FtpWebRequest]::Create("ftp://127.0.0.1:$FtpPort/")
        $req.Credentials = New-Object System.Net.NetworkCredential('administrator', 'REPLACE_WITH_SECRET', 'INSIGHT')
        $req.Method = [System.Net.WebRequestMethods+Ftp]::ListDirectory
        $r = $req.GetResponse(); $sr = New-Object IO.StreamReader($r.GetResponseStream())
        Say ('  LIST → ' + ($sr.ReadToEnd() -replace "`r?`n", ' '))
    } catch { Say ('  FTP 自检失败：' + $_.Exception.Message) }

    Say '-- 归档中心 500 诊断 --'
    Say ('  http://localhost:' + $CenterPort + '/health → ' + (Body ("http://localhost:$CenterPort/health")))
    Say ('  AppPool 状态：' + (Get-ItemProperty "IIS:\AppPools\MonitoringCenterPool" -ErrorAction SilentlyContinue).State)
    Say '  -- 失败请求跟踪/事件 --'
    Get-WinEvent -FilterHashtable @{ LogName='Application'; StartTime=(Get-Date).AddMinutes(-20) } -ErrorAction SilentlyContinue |
        Where-Object { $_.ProviderName -match 'AspNetCore|WAS|W3SVC' } | Select-Object -First 8 |
        ForEach-Object { Say ('  [' + $_.TimeCreated.ToString('HH:mm:ss') + '][' + $_.ProviderName + '] ' + ($_.Message -replace "`r?`n", ' ')) }
    $so = Get-ChildItem 'C:\SharePointMonitoring\Api\logs\stdout*' -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if ($so) { Say ('  stdout：' + $so.FullName); Get-Content $so.FullName -Tail 30 | ForEach-Object { Say ('    ' + $_) } } else { Say '  （无 stdout 日志）' }
} catch {
    Say ('!! 失败：' + $_.Exception.Message)
} finally {
    Say 'done'
    Save
}
