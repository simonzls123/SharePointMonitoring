<#
.SYNOPSIS
可靠地修改 Windows 服务的 binPath（用 CIM Win32_Service.Change，绕开 sc.exe 在 PowerShell 里的引号解析坑）。

.DESCRIPTION
现场（2026-09-22）：`& sc.exe config <svc> binPath= "..."` 在 PowerShell 里直接被 sc 当成语法错误打印用法
（带空格+引号的路径没被正确拆分），结果 binPath 没改成，服务依旧用旧 apphost 启动失败。
Win32_Service.Change 的 PathName 参数按字符串处理，不存在该问题。

用法示例（把服务改成 dotnet 托管）：
  .\Set-ServiceBinPath.ps1 -ServiceName SharePointMonitoring.Agent `
      -PathName '"C:\Program Files\dotnet\dotnet.exe" "C:\SharePointMonitoring\Agent\Monitoring.Agent.dll"'
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$ServiceName,
    [Parameter(Mandatory = $true)][string]$PathName,
    [switch]$StartAfter,
    [int]$WaitSeconds = 90,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\set-service-binpath.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# 设置 binPath " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " " + $ServiceName) -Encoding UTF8

$svc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if (-not $svc) { W ("服务不存在 " + $ServiceName); W "set-service-binpath-done"; exit 1 }
$before = (Get-CimInstance Win32_Service -Filter ("Name='" + $ServiceName + "'")).PathName
W ("原 binPath = " + $before)
W ("新 binPath = " + $PathName)

$r = Invoke-CimMethod -ClassName Win32_Service -MethodName Change -Arguments @{ Name = $ServiceName; PathName = $PathName }
W ("Win32_Service.Change ReturnValue = " + $r.ReturnValue + "（0 表示成功）")
Start-Sleep -Seconds 2
$after = (Get-CimInstance Win32_Service -Filter ("Name='" + $ServiceName + "'")).PathName
W ("回读 binPath = " + $after)
if ($after -ne $PathName) {
    W "!!! 回读与新值不一致，尝试 sc.exe（cmd 包装）兜底"
    $cmd = 'sc config {0} binPath= "{1}"' -f $ServiceName, ($PathName -replace '"', '\"')
    & cmd.exe /c $cmd 2>&1 | ForEach-Object { W ("  sc> " + $_) }
    Start-Sleep -Seconds 2
    W ("再次回读 = " + (Get-CimInstance Win32_Service -Filter ("Name='" + $ServiceName + "'")).PathName)
}

if ($StartAfter) {
    W "启动服务"
    try { Start-Service -Name $ServiceName -ErrorAction Stop } catch { W ("启动调用失败: " + $_.Exception.GetBaseException().Message) }
    $deadline = (Get-Date).AddSeconds($WaitSeconds)
    while ((Get-Date) -lt $deadline) {
        Start-Sleep -Seconds 5
        if ((Get-Service -Name $ServiceName).Status -eq 'Running') { break }
    }
    $q = Get-CimInstance Win32_Service -Filter ("Name='" + $ServiceName + "'")
    W ("最终状态={0} PID={1} ExitCode={2}" -f (Get-Service -Name $ServiceName).Status, $q.ProcessId, $q.ExitCode)
}
W "set-service-binpath-done"
