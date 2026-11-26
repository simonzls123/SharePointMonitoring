<#
.SYNOPSIS
直接改服务注册表 ImagePath 把 Agent 切成 dotnet.exe 托管（sc config / CIM Change 在 PowerShell 下都不可靠）。

.DESCRIPTION
现场（2026-09-22，.16）：
  - `& sc.exe config <svc> binPath= "..."` → sc 打印用法（参数没被正确拆分），binPath 没变；
  - `Invoke-CimMethod Win32_Service Change` → 回读也没变（ReturnValue 取到空）。
两条路都失败后改用最直接的写法：改 `HKLM\SYSTEM\CurrentControlSet\Services\<svc>\ImagePath`
（SCM 启动服务时就是读这个值），改完立即回读并重启服务验证。
#>
[CmdletBinding()]
param(
    [string]$ServiceName = 'SharePointMonitoring.Agent',
    [string]$InstallDir = 'C:\SharePointMonitoring\Agent',
    [string]$DllName = 'Monitoring.Agent.dll',
    [string]$DotnetExe = 'C:\Program Files\dotnet\dotnet.exe',
    [int]$WaitSeconds = 90,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\fix-agent-binpath-registry.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# 注册表改 ImagePath " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8

$reg = "HKLM:\SYSTEM\CurrentControlSet\Services\$ServiceName"
if (-not (Test-Path -LiteralPath $reg)) { W ("!!! 找不到服务注册表项 " + $reg); W "fix-agent-binpath-registry-done"; exit 1 }
$binPath = '"{0}" "{1}"' -f $DotnetExe, (Join-Path $InstallDir $DllName)
$before = (Get-ItemProperty -LiteralPath $reg).ImagePath
W ("原 ImagePath = " + $before)
W ("新 ImagePath = " + $binPath)

Stop-Service -Name $ServiceName -Force -ErrorAction SilentlyContinue
Start-Sleep -Seconds 2
try { Set-ItemProperty -LiteralPath $reg -Name ImagePath -Value $binPath -ErrorAction Stop; W "已写入注册表" } catch { W ("写注册表失败: " + $_.Exception.Message) }
Start-Sleep -Seconds 1
$after = (Get-ItemProperty -LiteralPath $reg).ImagePath
W ("回读 ImagePath = " + $after)
W ("SCM 侧看到的 binPath = " + (Get-CimInstance Win32_Service -Filter ("Name='" + $ServiceName + "'")).PathName)

W "启动服务"
try { Start-Service -Name $ServiceName -ErrorAction Stop } catch { W ("启动调用失败: " + $_.Exception.GetBaseException().Message) }
$deadline = (Get-Date).AddSeconds($WaitSeconds)
while ((Get-Date) -lt $deadline) {
    Start-Sleep -Seconds 5
    if ((Get-Service -Name $ServiceName).Status -eq 'Running') { break }
}
$s = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
$q = Get-CimInstance Win32_Service -Filter ("Name='" + $ServiceName + "'") -ErrorAction SilentlyContinue
W ("最终状态={0} PID={1} ExitCode={2}" -f $s.Status, $q.ProcessId, $q.ExitCode)
if ($s.Status -gt 0 -and $s.Status -ne 'Running') {
    W "失败取证："
    Get-WinEvent -FilterHashtable @{ LogName = 'Application'; StartTime = (Get-Date).AddMinutes(-4); Level = 1, 2, 3 } -MaxEvents 60 -ErrorAction SilentlyContinue |
        Where-Object { $_.ProviderName -match '\.NET Runtime|Application Error' -or $_.Message -match 'Monitoring.Agent' } |
        Select-Object -First 4 | ForEach-Object { W ("  [{0:HH:mm:ss}] {1}: {2}" -f $_.TimeCreated, $_.ProviderName, (($_.Message -split "`r?`n")[0])) }
}
W "fix-agent-binpath-registry-done"
