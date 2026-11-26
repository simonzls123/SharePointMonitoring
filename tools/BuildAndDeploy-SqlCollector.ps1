<#
.SYNOPSIS
在中心/采集机上重建并部署 Monitoring.SqlCollector（net10，dotnet 托管服务）。

.DESCRIPTION
之前只有 Configure-SqlCollector.ps1（改配置），没有**二进制**部署脚本，
结果现场出现过"改了代码但跑的还是旧 DLL"的怀疑（无法自证）。本脚本与 BuildAndDeploy-Worker.ps1 同构：
  dotnet publish → 停服务 → 备份安装目录 → robocopy → 还原现场 appsettings → 启服务 → 自检状态与 PID。

.EXAMPLE
.\tools\Run-OnSharePoint.ps1 -ScriptPath .\tools\BuildAndDeploy-SqlCollector.ps1 `
  -RemoteHost WIN-0HCOS5TO4J1 -LogFile C:\SharePointMonitoring\tools\build-deploy-sqlcollector.log `
  -LogDoneMarker build-deploy-sqlcollector-done
#>
[CmdletBinding()]
param(
    [string]$Project = 'C:\SharePointMonitoring\_src\src\Monitoring.SqlCollector\Monitoring.SqlCollector.csproj',
    [string]$InstallDir = 'C:\SharePointMonitoring\SqlCollector',
    [string]$ServiceName = 'SharePointMonitoring.SqlCollector',
    [string]$DllName = 'Monitoring.SqlCollector.dll',
    [string]$DotnetExe = 'C:\Program Files\dotnet\dotnet.exe',
    [int]$WaitSeconds = 90,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\build-deploy-sqlcollector.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value ("[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m) -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# 构建部署 SqlCollector " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8

$stage = Join-Path 'C:\SharePointMonitoring\_build' ("sqlcollector-" + (Get-Date -Format 'yyyyMMdd-HHmmss'))
New-Item -ItemType Directory -Path $stage -Force | Out-Null
W ("publish -> " + $stage)
& dotnet publish $Project -c Release -o $stage --nologo -v m 2>&1 | ForEach-Object { W ("  " + $_) }
W ("退出码 " + $LASTEXITCODE)
if (-not (Test-Path -LiteralPath (Join-Path $stage $DllName))) { W "!!! 产物缺少 DLL"; exit 1 }
$stageCount = @(Get-ChildItem -LiteralPath $stage -Recurse -File).Count
W ("产物文件数（含子目录）= {0}" -f $stageCount)

W ("停止服务 " + $ServiceName)
Stop-Service -Name $ServiceName -Force -ErrorAction SilentlyContinue
for ($i = 0; $i -lt 30; $i++) { $s = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue; if (-not $s -or $s.Status -eq 'Stopped') { break }; Start-Sleep -Seconds 1 }
$ts = Get-Date -Format 'yyyyMMdd-HHmmss'
Copy-Item -LiteralPath $InstallDir -Destination "$InstallDir.bak-$ts" -Recurse -Force -ErrorAction SilentlyContinue
W ("已备份 -> " + "$InstallDir.bak-$ts")
$keep = @()
foreach ($f in @('appsettings.json', 'appsettings.Development.json')) {
    $p = Join-Path $InstallDir $f
    if (Test-Path -LiteralPath $p) { $d = Join-Path $env:TEMP ("sqlcollector-$ts-$f"); Copy-Item -LiteralPath $p -Destination $d -Force; $keep += @{ f = $f; d = $d } }
}

& robocopy $stage $InstallDir /E /NFL /NDL /NJH /NJS /NP | Out-Null
W ("robocopy 退出码 " + $LASTEXITCODE)
foreach ($k in $keep) { Copy-Item -LiteralPath $k.d -Destination (Join-Path $InstallDir $k.f) -Force; W ("已还原现场配置 " + $k.f) }
$instCount = @(Get-ChildItem -LiteralPath $InstallDir -Recurse -File).Count
W ("安装目录文件数 = {0}（发布包 {1}）" -f $instCount, $stageCount)

$binPath = '"{0}" "{1}"' -f $DotnetExe, (Join-Path $InstallDir $DllName)
$reg = "HKLM:\SYSTEM\CurrentControlSet\Services\$ServiceName"
if (Test-Path -LiteralPath $reg) {
    $cur = (Get-ItemProperty -LiteralPath $reg).ImagePath
    if ($cur -ne $binPath) { Set-ItemProperty -LiteralPath $reg -Name ImagePath -Value $binPath; W ("ImagePath 已改为 " + $binPath + "（原 " + $cur + "）") }
    else { W "ImagePath 已经是 dotnet 托管" }
}

Start-Service -Name $ServiceName -ErrorAction SilentlyContinue
$deadline = (Get-Date).AddSeconds($WaitSeconds)
while ((Get-Date) -lt $deadline) { Start-Sleep -Seconds 5; if ((Get-Service -Name $ServiceName).Status -eq 'Running') { break } }
$q = Get-CimInstance Win32_Service -Filter ("Name='" + $ServiceName + "'") -ErrorAction SilentlyContinue
W ("服务状态={0} PID={1} ExitCode={2}" -f (Get-Service -Name $ServiceName).Status, $q.ProcessId, $q.ExitCode)
if ((Get-Service -Name $ServiceName).Status -ne 'Running') {
    Get-WinEvent -FilterHashtable @{ LogName = 'Application'; StartTime = (Get-Date).AddMinutes(-4); Level = 1, 2, 3 } -MaxEvents 60 -ErrorAction SilentlyContinue |
        Where-Object { $_.ProviderName -match '\.NET Runtime|Application Error' -or $_.Message -match 'SqlCollector' } |
        Select-Object -First 4 | ForEach-Object { W ("  [{0:HH:mm:ss}] {1}: {2}" -f $_.TimeCreated, $_.ProviderName, (($_.Message -split "`r?`n")[0])) }
}
W 'build-deploy-sqlcollector-done'
