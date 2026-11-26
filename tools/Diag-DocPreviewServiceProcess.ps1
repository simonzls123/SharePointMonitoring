<#
.SYNOPSIS
查清 DocPreview Windows 服务（C:\WebApps\DocPreview\DocPreview.exe）到底在干什么、监听哪个端口。

.DESCRIPTION
8080 由 IIS 站点（HTTP.SYS / PID 4）提供，而另有一个同名 Windows 服务在跑 —— 需要确认它是
1) 预览服务的第二实例（危险：抢端口）、2) 被预览调用的"业务系统模拟器"（测试脚手架）、还是 3) 残留。
只读：列进程监听端口/命令行、目录内容、appsettings、以及它对外的接口探测。
#>
[CmdletBinding()]
param(
    [string]$ServiceName = 'DocPreview',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\diag-docpreview-service.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# DocPreview 服务进程核查 " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8

$svc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if (-not $svc) { W "服务不存在"; W "diag-docpreview-service-done"; exit 0 }
$q = Get-CimInstance Win32_Service -Filter ("Name='" + $ServiceName + "'")
W ("服务 {0} 状态={1} PID={2} binPath={3}" -f $svc.Name, $svc.Status, $q.ProcessId, $q.PathName)
$proc = Get-Process -Id $q.ProcessId -ErrorAction SilentlyContinue
if ($proc) {
    $cmd = (Get-CimInstance Win32_Process -Filter ("ProcessId=" + $proc.Id)).CommandLine
    W ("  进程={0} 启动={1} 内存={2:N0} KB 命令行={3}" -f $proc.ProcessName, $proc.StartTime, ($proc.WorkingSet64 / 1KB), $cmd)
    $conns = Get-NetTCPConnection -OwningProcess $proc.Id -ErrorAction SilentlyContinue
    if (-not $conns) { W "  该进程没有 TCP 监听（说明它不提供 HTTP 服务）" }
    foreach ($c in $conns) { W ("  {0} 本地={1}:{2} 远端={3}:{4}" -f $c.State, $c.LocalAddress, $c.LocalPort, $c.RemoteAddress, $c.RemotePort) }
}

W ""
W "== 安装目录 =="
$dir = Split-Path -Parent ($q.PathName -replace '^"', '' -replace '".*$', '')
if (Test-Path -LiteralPath $dir) {
    Get-ChildItem -LiteralPath $dir | Select-Object -First 20 | ForEach-Object { W ("  {0}  {1}" -f $_.Name, $_.Length) }
    foreach ($f in @('appsettings.json', 'appsettings.Production.json', 'web.config')) {
        $p = Join-Path $dir $f
        if (Test-Path -LiteralPath $p) { W ("--- " + $f); Get-Content -LiteralPath $p -Raw -Encoding UTF8 | Select-Object -First 40 | ForEach-Object { W ("  " + $_) } }
    }
} else { W ("  找不到目录 " + $dir) }

W ""
W "== 常见端口探测（判断它是不是业务模拟器）=="
foreach ($port in @(8080, 8090, 8091, 5100, 5200, 5001)) {
    try {
        $r = Invoke-WebRequest ("http://127.0.0.1:$port/") -UseBasicParsing -TimeoutSec 4
        W ("  {0} -> {1} {2}" -f $port, $r.StatusCode, (($r.Content -replace "`r?`n", ' ').Substring(0, [Math]::Min(80, $r.Content.Length))))
    } catch { W ("  {0} -> 无响应/失败" -f $port) }
}
W "diag-docpreview-service-done"
