<#
.SYNOPSIS
在目标机上安装并启用 IIS FTP（按用户要求），用于文件传输。
#>
[CmdletBinding()]
param(
    [string]$Root = 'C:\SharePointMonitoring\_ftp',
    [int]$Port = 2121,
    [string]$SiteName = 'SPMonFTP',
    [string]$AllowUser = 'CONTOSO\svc-monitoring',
    [string]$LogFile = 'C:\SharePointMonitoring\tools\ftp-install.log'
)

$lines = New-Object System.Collections.Generic.List[string]
function Say([string]$t) { $lines.Add($t) | Out-Null; Write-Host $t }
function Save() { $lines | Set-Content -LiteralPath $LogFile -Encoding UTF8 }

try {
    Say "== 安装 IIS FTP $(Get-Date -Format 'HH:mm:ss') =="
    $feat = Install-WindowsFeature Web-Ftp-Server, Web-Ftp-Service, Web-Ftp-Extensibility -IncludeManagementTools 2>&1
    Say (($feat | Out-String).Trim())
    Save

    if (-not (Test-Path $Root)) { New-Item -ItemType Directory -Path $Root -Force | Out-Null }
    Import-Module WebAdministration -ErrorAction Stop

    if (Get-WebSite -Name $SiteName -ErrorAction SilentlyContinue) {
        Stop-Website -Name $SiteName -ErrorAction SilentlyContinue
        Remove-Website -Name $SiteName
        Say "已删除旧 FTP 站点"
    }
    New-WebFtpSite -Name $SiteName -Port $Port -PhysicalPath $Root -Force | Out-Null
    Start-Website -Name $SiteName
    Say "FTP 站点 $SiteName 已建立：ftp://<host>:$Port/ → $Root"

    # 认证：基础认证开、匿名关
    Set-WebConfigurationProperty -PSPath "IIS:\Sites\$SiteName" -Filter 'system.ftpServer/security/authentication/basicAuthentication' -Name enabled -Value $true
    Set-WebConfigurationProperty -PSPath "IIS:\Sites\$SiteName" -Filter 'system.ftpServer/security/authentication/anonymousAuthentication' -Name enabled -Value $false
    # 授权：指定账号可读写
    if (Test-Path "IIS:\Sites\$SiteName\ftpAuthorization") { Remove-WebConfigurationProperty -PSPath "IIS:\Sites\$SiteName" -Filter 'system.ftpServer/security/authorization' -Name '.' -AtElement @{ users = '*' } -ErrorAction SilentlyContinue }
    Add-WebConfiguration -PSPath "IIS:\Sites\$SiteName" -Filter 'system.ftpServer/security/authorization' -Value @{ accessType = 'Allow'; roles = ''; users = $AllowUser; permissions = 3 }
    # SSL：测试环境关闭
    Set-WebConfigurationProperty -PSPath "IIS:\Sites\$SiteName" -Filter 'system.ftpServer/security/ssl' -Name 'controlChannelPolicy' -Value 'SslAllow'
    Set-WebConfigurationProperty -PSPath "IIS:\Sites\$SiteName" -Filter 'system.ftpServer/security/ssl' -Name 'dataChannelPolicy' -Value 'SslAllow'

    $identity = 'IIS AppPool\DefaultAppPool'
    Say ((& icacls.exe $Root /grant "${AllowUser}:(OI)(CI)(M)" 2>&1 | Out-String).Trim())
    Save

    Say '-- 本机自测（LIST + 上传）--'
    try {
        $testFile = Join-Path $Root 'ftp-selftest.txt'
        'ftp selftest ' + (Get-Date -Format o) | Set-Content -LiteralPath $testFile -Encoding UTF8
        $req = [System.Net.FtpWebRequest]::Create("ftp://127.0.0.1:$Port/")
        $req.Credentials = New-Object System.Net.NetworkCredential('administrator', 'REPLACE_WITH_SECRET', 'INSIGHT')
        $req.Method = [System.Net.WebRequestMethods+Ftp]::ListDirectory
        $resp = $req.GetResponse()
        $reader = New-Object IO.StreamReader($resp.GetResponseStream())
        Say ("  LIST 返回：" + ($reader.ReadToEnd() -replace "`r?`n", ' '))
    } catch { Say ("  本机自测失败：" + $_.Exception.Message) }
} catch {
    Say ("!! 失败：" + $_.Exception.Message)
} finally {
    Say 'done'
    Save
}
