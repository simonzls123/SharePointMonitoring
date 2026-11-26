<#
.SYNOPSIS
把 Agent 部署为"dotnet.exe <dll>"托管方式（与 .19 一致），修掉 apphost 方式在 .16 起不来的问题。

.DESCRIPTION
现场（2026-09-22，192.0.2.1）：
  服务 binPath = C:\SharePointMonitoring\Agent\Monitoring.Agent.exe   ← apphost（早期自包含部署留下的）
  新构建是**框架依赖**发布（net10），apphost 启动时去应用目录找运行时，报：
      "You must install or update .NET … .NET location: <app 目录> … No frameworks were found."
  而同一目录用 `dotnet Monitoring.Agent.dll` 能正常启动（前提是发布产物完整含 runtimes/ 子目录）。
.19 的同类服务本来就是 `"C:\Program Files\dotnet\dotnet.exe" "...\Monitoring.Agent.dll"`，所以一直正常。

本脚本：停服务 → robocopy 全量铺包（含子目录！）→ 把 binPath 改成 dotnet.exe + dll → 起服务 → 回读状态/日志/心跳。
（第一版部署事故的教训：用 Get-ChildItem -File 拷贝会漏掉 runtimes/ 子目录，deps.json 要求的 RID 资产就没了。）

.EXAMPLE
.\Run-OnSharePoint.ps1 -ScriptPath .\tools\Deploy-AgentDotnetHost.ps1 -ScriptArguments '-StageDir C:\SharePointMonitoring\AgentNew' `
  -RemoteHost WIN-BTK47LMFDFJ -LogFile C:\SharePointMonitoring\tools\deploy-agent-dotnethost.log -LogDoneMarker deploy-agent-dotnethost-done
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$StageDir,
    [string]$InstallDir = 'C:\SharePointMonitoring\Agent',
    [string]$ServiceName = 'SharePointMonitoring.Agent',
    [string]$DllName = 'Monitoring.Agent.dll',
    [string]$DotnetExe = 'C:\Program Files\dotnet\dotnet.exe',
    [int]$WaitSeconds = 120,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\deploy-agent-dotnethost.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value ("[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m) -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# 部署 Agent(dotnet 托管) " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8

if (-not (Test-Path -LiteralPath (Join-Path $StageDir $DllName))) { throw "StageDir 缺少 $DllName" }
$stageCount = @(Get-ChildItem -LiteralPath $StageDir -Recurse -File).Count
W ("stage 文件数（含子目录）= {0}；含 runtimes={1}" -f $stageCount, (Test-Path -LiteralPath (Join-Path $StageDir 'runtimes')))

W ("停止服务 " + $ServiceName)
Stop-Service -Name $ServiceName -Force -ErrorAction SilentlyContinue
for ($i = 0; $i -lt 30; $i++) { $s = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue; if (-not $s -or $s.Status -eq 'Stopped') { break }; Start-Sleep -Seconds 1 }
$p = Get-Process -Name ([System.IO.Path]::GetFileNameWithoutExtension($DllName)) -ErrorAction SilentlyContinue
if ($p) { $p | Stop-Process -Force; Start-Sleep -Seconds 3 }

$ts = Get-Date -Format 'yyyyMMdd-HHmmss'
Copy-Item -LiteralPath $InstallDir -Destination "$InstallDir.bak-$ts" -Recurse -Force -ErrorAction SilentlyContinue
W ("已备份 -> " + "$InstallDir.bak-$ts")
$cfgKeep = Join-Path $env:TEMP ("agentcfg-$ts.json")
if (Test-Path -LiteralPath (Join-Path $InstallDir 'appsettings.json')) { Copy-Item -LiteralPath (Join-Path $InstallDir 'appsettings.json') -Destination $cfgKeep -Force }

# 全量铺包：必须 /E（含 runtimes/ 子目录）
& robocopy $StageDir $InstallDir /E /XF 'appsettings.json' 'appsettings.Development.json' /NFL /NDL /NJH /NJS /NP | Out-Null
W ("robocopy 退出码 " + $LASTEXITCODE)
if (Test-Path -LiteralPath $cfgKeep) { Copy-Item -LiteralPath $cfgKeep -Destination (Join-Path $InstallDir 'appsettings.json') -Force; W "现场配置已还原" }
$instCount = @(Get-ChildItem -LiteralPath $InstallDir -Recurse -File).Count
W ("安装目录文件数 = {0}；runtimes={1}" -f $instCount, (Test-Path -LiteralPath (Join-Path $InstallDir 'runtimes')))
if ($instCount -lt ($stageCount - 2)) { W "!!! 铺包后文件数明显少于发布包，检查是否有文件被占用" }

$binPath = '"{0}" "{1}"' -f $DotnetExe, (Join-Path $InstallDir $DllName)
W ("设置 binPath = " + $binPath)
& sc.exe config $ServiceName binPath= $binPath | ForEach-Object { W ("  sc> " + $_.Trim()) }

W "启动服务"
Start-Service -Name $ServiceName -ErrorAction SilentlyContinue
$deadline = (Get-Date).AddSeconds($WaitSeconds)
$ok = $false
while ((Get-Date) -lt $deadline) {
    Start-Sleep -Seconds 5
    $s = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
    if ($s.Status -eq 'Running') { $ok = $true; break }
}
$q = Get-CimInstance Win32_Service -Filter ("Name='" + $ServiceName + "'") -ErrorAction SilentlyContinue
W ("服务状态={0} PID={1} ExitCode={2}" -f (Get-Service -Name $ServiceName).Status, $q.ProcessId, $q.ExitCode)
if (-not $ok) {
    W "失败取证（.NET Runtime / SCM）："
    Get-WinEvent -FilterHashtable @{ LogName = 'Application'; StartTime = (Get-Date).AddMinutes(-3); Level = 1, 2, 3 } -MaxEvents 60 -ErrorAction SilentlyContinue |
        Where-Object { $_.ProviderName -match '\.NET Runtime|Application Error' -or $_.Message -match 'Monitoring.Agent' } |
        Select-Object -First 5 | ForEach-Object { W ("  [{0:HH:mm:ss}] {1}: {2}" -f $_.TimeCreated, $_.ProviderName, (($_.Message -split "`r?`n")[0])) }
}
W "deploy-agent-dotnethost-done"
