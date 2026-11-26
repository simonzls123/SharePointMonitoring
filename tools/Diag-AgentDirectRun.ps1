<#
.SYNOPSIS
在安装目录里直接前台运行 Agent（不经沙箱），拿到最原始的启动错误。

.DESCRIPTION
第二次部署到 192.0.2.1 后服务起不来，冒烟沙箱报缺失 System.Diagnostics.EventLog 192.0.2.26，
但安装目录里该 DLL 与 .19（正常）完全一致、deps.json 也列了这个包。
必须排除"沙箱复制漏文件"这个变量：这里直接在工作目录跑 install dir 里的 dll。
#>
[CmdletBinding()]
param(
    [string]$InstallDir = 'C:\SharePointMonitoring\Agent',
    [string]$DllName = 'Monitoring.Agent.dll',
    [int]$Seconds = 12,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\diag-agent-direct-run.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# Agent 直接前台运行 " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8

$dll = Join-Path $InstallDir $DllName
W ("dll = " + $dll + "  存在=" + (Test-Path -LiteralPath $dll))
W ("deps.json 里有 System.Diagnostics.EventLog: " + [bool](Select-String -Path (Join-Path $InstallDir 'Monitoring.Agent.deps.json') -Pattern 'System.Diagnostics.EventLog' -Quiet))
W ("安装目录里该 DLL 存在: " + (Test-Path -LiteralPath (Join-Path $InstallDir 'System.Diagnostics.EventLog.dll')))
W ("dotnet = " + (& dotnet --version 2>&1))

$o = Join-Path $env:TEMP ("direct-" + [guid]::NewGuid().ToString('N') + ".out")
$e = Join-Path $env:TEMP ("direct-" + [guid]::NewGuid().ToString('N') + ".err")
$p = Start-Process -FilePath 'dotnet' -ArgumentList @($dll) -WorkingDirectory $InstallDir -RedirectStandardOutput $o -RedirectStandardError $e -PassThru -WindowStyle Hidden
Start-Sleep -Seconds $Seconds
$alive = -not $p.HasExited
if ($alive) { Stop-Process -Id $p.Id -Force }
W ("  {0} 秒后仍存活: {1}" -f $Seconds, $alive)
if (Test-Path -LiteralPath $o) { Get-Content -LiteralPath $o -ErrorAction SilentlyContinue | Select-Object -First 10 | ForEach-Object { W ("  out: " + $_) } }
if (Test-Path -LiteralPath $e) { Get-Content -LiteralPath $e -ErrorAction SilentlyContinue | Select-Object -First 12 | ForEach-Object { W ("  err: " + $_) } }

W ""
W "== 同目录下 EventLog 相关文件 =="
Get-ChildItem -LiteralPath $InstallDir -Filter '*EventLog*' | ForEach-Object { W ("  {0}  {1} 字节  {2}" -f $_.Name, $_.Length, $_.LastWriteTime) }
W "diag-agent-direct-run-done"
