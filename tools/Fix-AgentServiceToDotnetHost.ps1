<#
.SYNOPSIS
把 Agent 服务改成 dotnet.exe 托管（参数不需要引号，专治传输层引号问题）。

.DESCRIPTION
.16 的服务 binPath 是 apphost（Monitoring.Agent.exe），在框架依赖发布下会报
"You must install or update .NET … No frameworks were found."（apphost 去应用目录找运行时）。
本脚本自己拼出 `"<dotnet>" "<dll>"` 并用 CIM Win32_Service.Change 写回，然后用 sc /Run? 不需要：
直接 Start-Service 并等待 Running。

只用简单参数（无空格路径），可以安全通过 Run-OnSharePoint 投送。
#>
[CmdletBinding()]
param(
    [string]$ServiceName = 'SharePointMonitoring.Agent',
    [string]$InstallDir = 'C:\SharePointMonitoring\Agent',
    [string]$DllName = 'Monitoring.Agent.dll',
    [string]$DotnetExe = 'C:\Program Files\dotnet\dotnet.exe',
    [int]$WaitSeconds = 90,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\fix-agent-dotnethost.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# 改 binPath 为 dotnet 托管 " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8

$svc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if (-not $svc) { W ("服务不存在 " + $ServiceName); W "fix-agent-dotnethost-done"; exit 1 }
$dll = Join-Path $InstallDir $DllName
$binPath = '"{0}" "{1}"' -f $DotnetExe, $dll
W ("目标 binPath = " + $binPath)
W ("dll 存在 = " + (Test-Path -LiteralPath $dll) + "；dotnet 存在 = " + (Test-Path -LiteralPath $DotnetExe))
W ("原 binPath = " + (Get-CimInstance Win32_Service -Filter ("Name='" + $ServiceName + "'")).PathName)

Stop-Service -Name $ServiceName -Force -ErrorAction SilentlyContinue
Start-Sleep -Seconds 2
$r = Invoke-CimMethod -ClassName Win32_Service -MethodName Change -Arguments @{ Name = $ServiceName; PathName = $binPath }
W ("Win32_Service.Change ReturnValue = " + $r.ReturnValue + "（0=成功）")
Start-Sleep -Seconds 2
$after = (Get-CimInstance Win32_Service -Filter ("Name='" + $ServiceName + "'")).PathName
W ("回读 binPath = " + $after)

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
if ($s.Status -ne 'Running') {
    W "失败取证："
    Get-WinEvent -FilterHashtable @{ LogName = 'Application'; StartTime = (Get-Date).AddMinutes(-4); Level = 1, 2, 3 } -MaxEvents 60 -ErrorAction SilentlyContinue |
        Where-Object { $_.ProviderName -match '\.NET Runtime|Application Error' -or $_.Message -match 'Monitoring.Agent' } |
        Select-Object -First 4 | ForEach-Object { W ("  [{0:HH:mm:ss}] {1}: {2}" -f $_.TimeCreated, $_.ProviderName, (($_.Message -split "`r?`n")[0])) }
}
W "fix-agent-dotnethost-done"
