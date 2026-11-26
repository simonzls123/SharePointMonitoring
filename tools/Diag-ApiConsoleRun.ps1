<#
.SYNOPSIS
在服务器上以控制台方式跑中心 API exe，抓取启动异常（服务方式只给 1053，看不到原因）。
#>
[CmdletBinding()]
param(
    [string]$ApiDir = 'C:\SharePointMonitoring\Api',
    [int]$Seconds = 25,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\diag-api-console.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}
W "=== 0) 停掉 Python/服务占用的旧实例 ==="
Get-Service -Name 'SharePointMonitoring.Api' -ErrorAction SilentlyContinue | ForEach-Object {
    if ($_.Status -ne 'Stopped') { Stop-Service -Name $_.Name -Force; Start-Sleep -Seconds 3 }
    W ("服务状态={0}" -f (Get-Service -Name $_.Name).Status)
}
foreach ($p in (Get-Process -Name 'Monitoring.Api' -ErrorAction SilentlyContinue)) {
    W ("杀掉残留进程 PID={0}" -f $p.Id); Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue
}

W "=== 1) 控制台方式启动 ==="
$exe = Join-Path $ApiDir 'Monitoring.Api.exe'
$outFile = Join-Path $env:TEMP 'api-console.out.txt'
$errFile = Join-Path $env:TEMP 'api-console.err.txt'
Remove-Item -LiteralPath $outFile, $errFile -Force -ErrorAction SilentlyContinue
$env:ASPNETCORE_ENVIRONMENT = 'Production'
$proc = Start-Process -FilePath $exe -WorkingDirectory $ApiDir -PassThru -WindowStyle Hidden `
    -RedirectStandardOutput $outFile -RedirectStandardError $errFile
W ("启动 PID={0}，等待 {1}s …" -f $proc.Id, $Seconds)
Start-Sleep -Seconds $Seconds
$alive = -not $proc.HasExited
W ("进程存活={0}" -f $alive)
try { $code = if ($proc.HasExited) { $proc.ExitCode } else { $null }; W ("退出码={0}" -f $code) } catch { }

W "=== 2) stdout（尾部 60 行）==="
if (Test-Path -LiteralPath $outFile) { Get-Content -LiteralPath $outFile -Encoding UTF8 -Tail 60 | ForEach-Object { W ("  " + $_) } } else { W '（无 stdout）' }
W "=== 3) stderr（尾部 60 行）==="
if (Test-Path -LiteralPath $errFile) { Get-Content -LiteralPath $errFile -Encoding UTF8 -Tail 60 | ForEach-Object { W ("  " + $_) } } else { W '（无 stderr）' }

W "=== 4) 收尾 ==="
if (-not $proc.HasExited) { Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue; W "已停掉控制台实例" }
Start-Service -Name 'SharePointMonitoring.Api' -ErrorAction Continue
Start-Sleep -Seconds 5
W ("服务状态={0}" -f (Get-Service -Name 'SharePointMonitoring.Api').Status)
W 'diag-api-console-done'
