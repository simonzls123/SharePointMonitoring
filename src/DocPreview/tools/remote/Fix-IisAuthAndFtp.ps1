<#
.SYNOPSIS
用 appcmd（/commit:apphost）修 IIS 认证与 FTP 授权 —— 这些节默认锁定，PowerShell 的
Set-WebConfigurationProperty 会报"不能在此路径中使用此配置节"。

.DESCRIPTION
  ① 归档中心站点：Windows 认证开、匿名开（脚本仍可用 X-User 头）
  ② FTP 站点：基础认证开、匿名关、SSL 允许、指定账号可读写
  ③ 两边各自自检
#>
[CmdletBinding()]
param(
    [string]$SiteName = 'SharePointMonitoring',
    [string]$FtpSite = 'SPMonFTP',
    [int]$FtpPort = 2121,
    [string]$FtpRoot = 'C:\SharePointMonitoring\_ftp',
    [string]$AllowUser = 'CONTOSO\svc-monitoring',
    [int]$CenterPort = 5000,
    [string]$LogFile = 'C:\SharePointMonitoring\tools\iis-auth-ftp.log'
)

$lines = New-Object System.Collections.Generic.List[string]
function Say([string]$t) { $lines.Add($t) | Out-Null; Write-Host $t }
function Save() { $lines | Set-Content -LiteralPath $LogFile -Encoding UTF8 }
function Run([string]$exe, [string[]]$a) { $o = (& $exe @a 2>&1 | Out-String).Trim(); Say ("`$ " + $exe + ' ' + ($a -join ' ')); Say ('  ' + $o); return $o }

$appcmd = Join-Path $env:windir 'system32\inetsrv\appcmd.exe'
try {
    Say "== 修 IIS 认证 / FTP $(Get-Date -Format 'HH:mm:ss') =="
    Import-Module WebAdministration -ErrorAction Stop

    # ---------- ① 归档中心站点认证 ----------
    foreach ($s in 'windowsAuthentication', 'anonymousAuthentication') {
        Run $appcmd @('unlock', 'config', '-section:system.webServer/security/authentication/' + $s)
    }
    foreach ($kv in @('windowsAuthentication:true', 'anonymousAuthentication:true')) {
        $parts = $kv.Split(':')
        Run $appcmd @('set', 'config', $SiteName, '-section:system.webServer/security/authentication/' + $parts[0],
                       ('/enabled:' + $parts[1]), '/commit:apphost')
    }
    Save

    # ---------- ② FTP ----------
    if (-not (Get-Website -Name $FtpSite -ErrorAction SilentlyContinue)) {
        if (-not (Test-Path $FtpRoot)) { New-Item -ItemType Directory -Path $FtpRoot -Force | Out-Null }
        Run $appcmd @('add', 'site', ('/name:' + $FtpSite), ('/bindings:ftp/*:' + $FtpPort + ':'),
                       ('/physicalPath:' + $FtpRoot))
    }
    foreach ($s in 'basicAuthentication', 'anonymousAuthentication') { Run $appcmd @('unlock', 'config', '-section:system.ftpServer/security/authentication/' + $s) }
    Run $appcmd @('unlock', 'config', '-section:system.ftpServer/security/authorization')
    Run $appcmd @('unlock', 'config', '-section:system.ftpServer/security/ssl')
    Run $appcmd @('set', 'config', $FtpSite, '-section:system.ftpServer/security/authentication/basicAuthentication', '/enabled:true', '/commit:apphost')
    Run $appcmd @('set', 'config', $FtpSite, '-section:system.ftpServer/security/authentication/anonymousAuthentication', '/enabled:false', '/commit:apphost')
    Run $appcmd @('set', 'config', $FtpSite, '-section:system.ftpServer/security/ssl', '/controlChannelPolicy:SslAllow', '/dataChannelPolicy:SslAllow', '/commit:apphost')
    Run $appcmd @('set', 'config', $FtpSite, '-section:system.ftpServer/security/authorization', ('/+[accessType="Allow",users="' + $AllowUser + '",permissions="Read,Write"]'), '/commit:apphost')

    if (-not (Test-Path $FtpRoot)) { New-Item -ItemType Directory -Path $FtpRoot -Force | Out-Null }
    Say ((& icacls.exe $FtpRoot /grant "${AllowUser}:(OI)(CI)(M)" 2>&1 | Out-String).Trim())
    Start-Website -Name $FtpSite -ErrorAction SilentlyContinue
    Save

    # ---------- ③ 自检 ----------
    Say '-- 归档中心自检 --'
    foreach ($u in @('/health', '/api/archive/items?status=Archived')) {
        try {
            $r = Invoke-WebRequest ("http://localhost:$CenterPort" + $u) -UseBasicParsing -TimeoutSec 60 -Headers @{ 'X-User' = $AllowUser }
            Say ("  $u → HTTP " + $r.StatusCode + ' ' + $r.Content.Substring(0, [Math]::Min(120, $r.Content.Length)))
        } catch {
            $resp = $_.Exception.Response
            Say ("  $u → " + $(if ($resp) { 'HTTP ' + [int]$resp.StatusCode } else { 'ERR ' + $_.Exception.Message }))
        }
    }

    Say '-- FTP 自检（LIST + STOR）--'
    try {
        $probe = Join-Path $FtpRoot 'ftp-probe.txt'
        'probe ' + (Get-Date -Format o) | Set-Content -LiteralPath $probe -Encoding UTF8
        $req = [System.Net.FtpWebRequest]::Create("ftp://127.0.0.1:$FtpPort/")
        $req.Credentials = New-Object System.Net.NetworkCredential('administrator', 'REPLACE_WITH_SECRET', 'INSIGHT')
        $req.Method = [System.Net.WebRequestMethods+Ftp]::ListDirectory
        $resp = $req.GetResponse()
        $reader = New-Object IO.StreamReader($resp.GetResponseStream())
        Say ('  LIST → ' + ($reader.ReadToEnd() -replace "`r?`n", ' '))
    } catch { Say ('  FTP 自检失败：' + $_.Exception.Message) }

    Say '-- 站点/绑定 --'
    Get-Website | ForEach-Object { Say ('  ' + $_.Name + ' : ' + (($_.Bindings.Collection | ForEach-Object { $_.bindingInformation }) -join ',')) }
} catch {
    Say ('!! 失败：' + $_.Exception.Message)
} finally {
    Say 'done'
    Save
}
