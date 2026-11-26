<#
.SYNOPSIS
定位"apphost（Monitoring.Agent.exe）起不来、dotnet dll 能起来"的原因：x64/x86 运行时到底装了哪些。
#>
[CmdletBinding()]
param(
    [string]$InstallDir = 'C:\SharePointMonitoring\Agent',
    [string]$ExeName = 'Monitoring.Agent.exe',
    [int]$Seconds = 8,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\diag-apphost-runtime.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# apphost 运行时解析 " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8

W "== 两套 dotnet 安装 =="
foreach ($root in @('C:\Program Files\dotnet', 'C:\Program Files (x86)\dotnet')) {
    W ("--- " + $root + "  存在=" + (Test-Path -LiteralPath $root))
    if (-not (Test-Path -LiteralPath $root)) { continue }
    foreach ($sub in @('Microsoft.NETCore.App', 'Microsoft.AspNetCore.App')) {
        $d = Join-Path $root ("shared\" + $sub)
        if (Test-Path -LiteralPath $d) { (Get-ChildItem -LiteralPath $d -Directory | ForEach-Object { $_.Name }) | ForEach-Object { W ("    {0} {1}" -f $sub, $_) } }
        else { W ("    {0} <无>" -f $sub) }
    }
    $exe = Join-Path $root 'dotnet.exe'
    if (Test-Path -LiteralPath $exe) { W ("    dotnet.exe --version: " + (& $exe --version 2>&1)) }
}

W ""
W "== runtimeconfig 要求 =="
$rc = Join-Path $InstallDir ([System.IO.Path]::ChangeExtension($ExeName, '.runtimeconfig.json'))
if (Test-Path -LiteralPath $rc) { W ("  " + ((Get-Content -LiteralPath $rc -Raw) -replace "\r?\n", ' ')) }

W ""
W "== apphost 直接前台运行 =="
$exePath = Join-Path $InstallDir $ExeName
if (Test-Path -LiteralPath $exePath) {
    $o = Join-Path $env:TEMP ("apphost-" + [guid]::NewGuid().ToString('N') + ".out")
    $e = Join-Path $env:TEMP ("apphost-" + [guid]::NewGuid().ToString('N') + ".err")
    $p = Start-Process -FilePath $exePath -WorkingDirectory $InstallDir -RedirectStandardOutput $o -RedirectStandardError $e -PassThru -WindowStyle Hidden
    Start-Sleep -Seconds $Seconds
    $alive = -not $p.HasExited
    if ($alive) { Stop-Process -Id $p.Id -Force }
    W ("  {0} 秒后仍存活: {1}" -f $Seconds, $alive)
    if (Test-Path -LiteralPath $e) { Get-Content -LiteralPath $e -ErrorAction SilentlyContinue | Select-Object -First 8 | ForEach-Object { W ("  err: " + $_) } }
    if (Test-Path -LiteralPath $o) { Get-Content -LiteralPath $o -ErrorAction SilentlyContinue | Select-Object -First 5 | ForEach-Object { W ("  out: " + $_) } }
} else { W ("  找不到 " + $exePath) }

W ""
W "== dotnet dll 前台运行（对照）=="
$dll = Join-Path $InstallDir ([System.IO.Path]::ChangeExtension($ExeName, '.dll'))
$o2 = Join-Path $env:TEMP ("dlldirect-" + [guid]::NewGuid().ToString('N') + ".out")
$e2 = Join-Path $env:TEMP ("dlldirect-" + [guid]::NewGuid().ToString('N') + ".err")
$p2 = Start-Process -FilePath 'dotnet' -ArgumentList @($dll) -WorkingDirectory $InstallDir -RedirectStandardOutput $o2 -RedirectStandardError $e2 -PassThru -WindowStyle Hidden
Start-Sleep -Seconds $Seconds
$alive2 = -not $p2.HasExited
if ($alive2) { Stop-Process -Id $p2.Id -Force }
W ("  {0} 秒后仍存活: {1}" -f $Seconds, $alive2)
if (Test-Path -LiteralPath $e2) { Get-Content -LiteralPath $e2 -ErrorAction SilentlyContinue | Select-Object -First 6 | ForEach-Object { W ("  err: " + $_) } }
if (Test-Path -LiteralPath $o2) { Get-Content -LiteralPath $o2 -ErrorAction SilentlyContinue | Select-Object -First 4 | ForEach-Object { W ("  out: " + $_) } }
W "diag-apphost-runtime-done"
