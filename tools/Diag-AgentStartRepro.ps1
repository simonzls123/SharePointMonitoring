<#
.SYNOPSIS
前台运行新/旧 Agent 程序集，找出"服务起来但 30 秒不向 SCM 报到（7009）"的真正原因。

.DESCRIPTION
对照实验：
  1) 打印 dotnet 运行时/SDK 清单与 runtimeconfig 要求的框架版本；
  2) 直接以前台进程运行**新发布**的 dll，抓 stdout/stderr，看它停在哪一步；
  3) 用**部署前的备份目录**里的 dll 做同样的事，确认是否是新版本引入的问题；
  4) 打印两个 dll 的版本号与时间戳。
每个进程最多观察 25 秒，之后强制结束。
#>
[CmdletBinding()]
param(
    [string]$NewAgentDll = 'C:\SharePointMonitoring\Agent\Monitoring.Agent.dll',
    [string]$OldAgentDll = '',
    [string]$NewSqlDll = 'C:\SharePointMonitoring\SqlCollector\Monitoring.SqlCollector.dll',
    [string]$OldSqlDll = '',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\diag-agent-start-repro.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# agent start repro " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8

W "== dotnet =="
W ("dotnet --version : " + (& dotnet --version 2>&1))
W "--- runtimes ---"
& dotnet --list-runtimes 2>&1 | ForEach-Object { W ("  " + $_) }
W "--- sdks ---"
& dotnet --list-sdks 2>&1 | ForEach-Object { W ("  " + $_) }

foreach ($dll in @($NewAgentDll, $NewSqlDll)) {
    $rc = [System.IO.Path]::ChangeExtension($dll, '.runtimeconfig.json')
    if (Test-Path -LiteralPath $rc) {
        W ("--- runtimeconfig: " + $rc)
        W ("    " + ((Get-Content -LiteralPath $rc -Raw) -replace "`r?`n", ' '))
    }
}

function RunDll([string]$label, [string]$dll, [int]$seconds) {
    if ([string]::IsNullOrWhiteSpace($dll) -or -not (Test-Path -LiteralPath $dll)) { W ("--- " + $label + ": 跳过（不存在）"); return }
    $fi = Get-Item -LiteralPath $dll
    $ver = (Get-Item -LiteralPath $dll).VersionInfo.FileVersion
    W ""
    W ("== " + $label + " ==")
    W ("  dll: " + $dll)
    W ("  写入时间: " + $fi.LastWriteTime + "   文件版本: " + $ver + "   " + $fi.Length + " bytes")
    $stdout = Join-Path $env:TEMP ("repro-" + [guid]::NewGuid().ToString('N') + ".out.txt")
    $stderr = Join-Path $env:TEMP ("repro-" + [guid]::NewGuid().ToString('N') + ".err.txt")
    $p = Start-Process -FilePath 'dotnet' -ArgumentList @($dll) -RedirectStandardOutput $stdout -RedirectStandardError $stderr -PassThru -WindowStyle Hidden
    Start-Sleep -Seconds $seconds
    $alive = -not $p.HasExited
    W ("  " + $seconds + " 秒后仍存活: " + $alive + "  (PID " + $p.Id + ")")
    if ($alive) { try { Stop-Process -Id $p.Id -Force } catch { } }
    Start-Sleep -Seconds 2
    W "  --- stdout ---"
    if (Test-Path -LiteralPath $stdout) { Get-Content -LiteralPath $stdout -Encoding UTF8 -ErrorAction SilentlyContinue | Select-Object -First 25 | ForEach-Object { W ("    " + $_) } }
    W "  --- stderr ---"
    if (Test-Path -LiteralPath $stderr) { Get-Content -LiteralPath $stderr -Encoding UTF8 -ErrorAction SilentlyContinue | Select-Object -First 25 | ForEach-Object { W ("    " + $_) } }
    try { Remove-Item -LiteralPath $stdout, $stderr -Force -ErrorAction SilentlyContinue } catch { }
}

RunDll 'NEW Monitoring.Agent' $NewAgentDll 25
if ($OldAgentDll) { RunDll 'OLD Monitoring.Agent(备份)' $OldAgentDll 15 }
RunDll 'NEW Monitoring.SqlCollector' $NewSqlDll 25
if ($OldSqlDll) { RunDll 'OLD Monitoring.SqlCollector(备份)' $OldSqlDll 15 }

W ""
W "done"
