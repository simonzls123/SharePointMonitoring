<#
.SYNOPSIS
修好"Windows 客户端映射 WebDAV（http://，非 HTTPS）输入账号密码也不行"的默认设置（**在客户端机器上跑，需管理员**）。

.DESCRIPTION
Windows 的 WebDAV 重定向器（WebClient 服务）有三个默认值会让 HTTP 站点直接不可用：
  1) WebClient 服务默认"已禁用/手动" → 连映射都做不了（错误 67 / 0x80070043）；
  2) BasicAuthLevel 默认 1 = **只允许 HTTPS 上用 Basic 认证** → 我们的站点是 http://，Basic 一律被拒
     （症状：反复弹凭据框、最后还是失败）；
  3) FileSizeLimitInBytes 默认 50,000,000 字节（≈47.7MB）→ **归档的 50MB 文件被卡住**
     （症状：复制/打开失败或 0 字节；实测 52,428,800 字节的文件在默认值下过不去）。
另外本脚本顺带清理"输错密码后被缓存的坏凭据"（重定向器会一直复用错的凭据，导致后来输对也不行）。

.EXAMPLE
# 查看现状（不改）
.\Fix-WebDavClient.ps1 -Check
# 修好（管理员）
.\Fix-WebDavClient.ps1 -Server 192.0.2.3 -Fix
# 直接映射一个库（用 IP + %20 处理空格；账号必须带域/机器前缀）
.\Fix-WebDavClient.ps1 -Server 192.0.2.3 -Map "Z:" -LibraryUrl "http://192.0.2.3/sites/ArchTest01/Shared%20Documents/deep-r3" -User "CONTOSO\svc-monitoring"
#>
[CmdletBinding()]
param(
    [string]$Server = '192.0.2.3',
    [string]$LibraryUrl = '',
    [string]$Map = '',
    [string]$User = 'CONTOSO\svc-monitoring',
    [string]$Password = '',
    [switch]$Check,
    [switch]$Fix
)
$ErrorActionPreference = 'Continue'
$key = 'HKLM:\SYSTEM\CurrentControlSet\Services\WebClient\Parameters'
function Show-State {
    $svc = Get-Service WebClient -ErrorAction SilentlyContinue
    Write-Host ("WebClient 服务            ：{0}（启动类型 {1}）" -f $(if ($svc) { $svc.Status } else { '不存在' }), $(if ($svc) { $svc.StartType } else { '-' }))
    $p = Get-ItemProperty -Path $key -ErrorAction SilentlyContinue
    Write-Host ("BasicAuthLevel            ：{0}（1=仅 HTTPS 允许 Basic，2=HTTP 也允许；建议 2）" -f $p.BasicAuthLevel)
    Write-Host ("FileSizeLimitInBytes      ：{0}（默认 50000000≈47.7MB；建议 4294967295）" -f $p.FileSizeLimitInBytes)
    Write-Host ("UseBasicAuth              ：{0}" -f $p.UseBasicAuth)
}
Write-Host '=== 现状 ==='; Show-State

if ($Check -and -not $Fix) {
    Write-Host ''
    Write-Host '提示：把上面三项按建议值改好后重启 WebClient 服务（本脚本 -Fix 会做）。'
    return
}

if ($Fix) {
    $isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    if (-not $isAdmin) { Write-Warning '需要管理员权限才能改注册表/服务，请用"以管理员身份运行"重开 PowerShell。' }
    else {
        Set-Service -Name WebClient -StartupType Automatic -ErrorAction Continue
        if ((Get-Service WebClient).Status -ne 'Running') { Start-Service WebClient -ErrorAction Continue }
        Set-ItemProperty -Path $key -Name BasicAuthLevel -Value 2 -Type DWord
        Set-ItemProperty -Path $key -Name FileSizeLimitInBytes -Value 4294967295 -Type DWord
        # 清缓存（重定向器会把上一次的失败/过期凭据一直带着用）
        Write-Host '清理旧映射与缓存凭据…'
        & net use * /delete /y 2>&1 | Out-Null
        $listed = (& cmdkey /list) -join "`n"
        if ($listed -match [regex]::Escape($Server)) { & cmdkey "/delete:$Server" 2>&1 | Out-Null }
        Restart-Service WebClient -Force -ErrorAction Continue
        Write-Host '=== 改完 ==='; Show-State
    }
}

if ($Map -and $LibraryUrl) {
    $cred = if ($Password) { $Password } else { Read-Host -Prompt ("输入 {0} 的口令" -f $User) -AsSecureString | ConvertFrom-SecureString -AsPlainText }
    & net use $Map /delete /y 2>&1 | Out-Null
    Write-Host ("映射 {0} → {1}" -f $Map, $LibraryUrl)
    $out = & net use $Map $LibraryUrl $cred "/user:$User" 2>&1
    $out | ForEach-Object { Write-Host ('  ' + $_) }
    Start-Sleep -Seconds 2
    if (Test-Path ($Map + '\')) {
        Write-Host '映射可用，目录内容：'
        Get-ChildItem ($Map + '\') -ErrorAction Continue | Select-Object Name, Length | Format-Table -AutoSize | Out-String -Width 120 | Write-Host
    } else { Write-Warning '映射不可用，请把这段输出发我（含错误码）。' }
}
