<#
.SYNOPSIS
身份探针：确认某台 VM 到底是谁（主机名 / 登录账号 / 身份标记 / 操作系统版本），只读、不改任何状态。

.DESCRIPTION
用途：验证 tools\Run-OnSharePoint.ps1 的「IP 漂移自愈」是否真的把任务投到了正确的机器上。
典型用法（故意传一个过期地址，看它按身份标记纠正到当前地址）：
  $env:ARCHIVE_REMOTE_PASSWORD='...'
  .\tools\Run-OnSharePoint.ps1 -ScriptPath tools\Probe-VmIdentity.ps1 -RemoteHost 192.0.2.9 `
      -LogFile C:\SharePointMonitoring\tools\probe-vm-identity.log -LogDoneMarker probe-done

现场踩过的坑（2026-09-23）：192.0.2.1 的 445 也通，但它**已经不是**我们管理的 VM
（SMB 上读不到身份标记）——所以"端口通"不能当身份确认，Run-OnSharePoint.ps1 现在
对裸 IP 会先读 runtime-vm-id.txt，读不到就拒绝执行。
#>
$log = 'C:\SharePointMonitoring\tools\probe-vm-identity.log'
Set-Content -LiteralPath $log -Value ("probe start " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8
Add-Content -LiteralPath $log -Value ("COMPUTERNAME=" + $env:COMPUTERNAME)
Add-Content -LiteralPath $log -Value ("USERDOMAIN\USERNAME=" + $env:USERDOMAIN + '\' + $env:USERNAME)
$markerPath = 'C:\SharePointMonitoring\runtime-vm-id.txt'
if (Test-Path -LiteralPath $markerPath) {
    Add-Content -LiteralPath $log -Value ("vm-id marker=" + (Get-Content -LiteralPath $markerPath -Raw -Encoding UTF8).Trim())
} else {
    Add-Content -LiteralPath $log -Value 'vm-id marker=(missing)'
}
try {
    $os = Get-CimInstance -ClassName Win32_OperatingSystem -ErrorAction Stop
    Add-Content -LiteralPath $log -Value ("os=" + $os.Caption + " build=" + $os.BuildNumber)
} catch { Add-Content -LiteralPath $log -Value ("os=ERR " + $_.Exception.Message) }
Add-Content -LiteralPath $log -Value 'probe-done'
