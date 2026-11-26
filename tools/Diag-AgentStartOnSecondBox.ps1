<#
.SYNOPSIS
第二台机器上 Agent 起不来时的取证：运行时清单 + 冒烟启动 + SCM 错误。
#>
[CmdletBinding()]
param(
    [string]$ServiceName = 'SharePointMonitoring.Agent',
    [string]$InstallDir = 'C:\SharePointMonitoring\Agent',
    [string]$DllName = 'Monitoring.Agent.dll',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\diag-agent-start-second.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# 第二台 Agent 启动取证 " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8

W "== dotnet 运行时/SDK =="
W ("  dotnet --version: " + (& dotnet --version 2>&1))
& dotnet --list-runtimes 2>&1 | ForEach-Object { W ("  RT " + $_) }
& dotnet --list-sdks 2>&1 | ForEach-Object { W ("  SDK " + $_) }

$dll = Join-Path $InstallDir $DllName
W ""
W ("== 产物 ==")
if (Test-Path -LiteralPath $dll) { W ("  {0}  {1} 字节  写入 {2}" -f $dll, (Get-Item -LiteralPath $dll).Length, (Get-Item -LiteralPath $dll).LastWriteTime) }
else { W ("  !!! 缺少 " + $dll) }
$rc = [System.IO.Path]::ChangeExtension($dll, '.runtimeconfig.json')
if (Test-Path -LiteralPath $rc) { W ("  runtimeconfig: " + ((Get-Content -LiteralPath $rc -Raw) -replace "\r?\n", ' ')) }

W ""
W "== 服务状态 =="
$s = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($s) {
    $q = Get-CimInstance Win32_Service -Filter ("Name='" + $ServiceName + "'")
    W ("  {0} 状态={1} 启动={2} StartName={3} PID={4} ExitCode={5}" -f $s.Name, $s.Status, $s.StartType, $q.StartName, $q.ProcessId, $q.ExitCode)
    try { Start-Service -Name $ServiceName -ErrorAction Stop; W "  启动调用成功" } catch { W ("  启动失败: " + $_.Exception.GetBaseException().Message) }
    Start-Sleep -Seconds 5
    W ("  启动后状态: " + (Get-Service -Name $ServiceName).Status)
}

W ""
W "== 前台冒烟（现场配置，12 秒）=="
$sandbox = Join-Path $env:TEMP ("smoke-" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $sandbox -Force | Out-Null
& robocopy $InstallDir $sandbox /E /XF 'appsettings.json' 'appsettings.Development.json' /NFL /NDL /NJH /NJS /NP | Out-Null
foreach ($f in @('appsettings.json', 'appsettings.Development.json')) {
    $p = Join-Path $InstallDir $f
    if (Test-Path -LiteralPath $p) { Copy-Item -LiteralPath $p -Destination (Join-Path $sandbox $f) -Force }
}
$o = Join-Path $env:TEMP ("smoke-" + [guid]::NewGuid().ToString('N') + ".out")
$e = Join-Path $env:TEMP ("smoke-" + [guid]::NewGuid().ToString('N') + ".err")
$p = Start-Process -FilePath 'dotnet' -ArgumentList @((Join-Path $sandbox $DllName)) -RedirectStandardOutput $o -RedirectStandardError $e -PassThru -WindowStyle Hidden
Start-Sleep -Seconds 12
$alive = -not $p.HasExited
if ($alive) { Stop-Process -Id $p.Id -Force }
W ("  12 秒后仍存活: " + $alive)
if (Test-Path -LiteralPath $o) { Get-Content -LiteralPath $o -ErrorAction SilentlyContinue | Select-Object -First 12 | ForEach-Object { W ("    out: " + $_) } }
if (Test-Path -LiteralPath $e) { Get-Content -LiteralPath $e -ErrorAction SilentlyContinue | Select-Object -First 12 | ForEach-Object { W ("    err: " + $_) } }
W "diag-agent-start-second-done"
