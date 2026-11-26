<#
.SYNOPSIS
重启 SharePoint 服务器（用于让 WebDAV 重定向器等"安装后需重启"的功能生效）。

.DESCRIPTION
由 tools/Run-OnSharePoint.ps1 投送到目标服务器本地执行（以农场管理员身份）：
先写日志（含原因），再调用 shutdown.exe /r /f。重启后由调用方轮询恢复并跑验收。
#>
[CmdletBinding()]
param(
    [int]$DelaySeconds = 5,
    [string]$Reason = 'Activate WebDAV Redirector for A14 verification',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\reboot.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}

W "=== 重启前状态 ==="
foreach ($s in @('SharePointMonitoring.Api', 'SharePointMonitoring.Worker', 'SharePointMonitoring.Agent', 'SharePointMonitoring.SqlCollector', 'W3SVC', 'SPTimerV4')) {
    $svc = Get-Service -Name $s -ErrorAction SilentlyContinue
    if ($svc) { W ("{0} = {1} / {2}" -f $s, $svc.Status, $svc.StartType) } else { W "$s 不存在" }
}
W ("待生效功能 WebDAV-Redirector Installed={0}" -f (Get-WindowsFeature -Name WebDAV-Redirector -ErrorAction SilentlyContinue).Installed)
W "reboot-issued"
W ("执行 shutdown /r /f /t {0} /c '{1}'" -f $DelaySeconds, $Reason)
$out = & shutdown.exe /r /f /t $DelaySeconds /c $Reason 2>&1
W ("shutdown 退出码={0} 输出={1}" -f $LASTEXITCODE, ($out -join ' '))
W "reboot-farm-done"
