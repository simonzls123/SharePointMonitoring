<#
.SYNOPSIS
诊断中心服务（SharePointMonitoring.Api / Worker）的启动方式与运行时依赖。

.DESCRIPTION
打印服务 binPath、本机已安装 .NET 运行时、发布目录的 runtimeconfig.json、以及日志目录尾巴。
用于定位"服务起来了但归档接口 500"这类运行时/加载问题。
#>
[CmdletBinding()]
param(
    [string[]]$Services = @('SharePointMonitoring.Api', 'SharePointMonitoring.Worker'),
    [string]$ApiDir = 'C:\SharePointMonitoring\Api',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\diag-apiservice.log'
)

$ErrorActionPreference = 'Continue'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}

foreach ($s in $Services) {
    W "=== $s ==="
    $qc = & sc.exe qc $s 2>&1
    foreach ($line in $qc) { W ("  " + $line) }
}

W "=== dotnet 运行时 ==="
foreach ($line in (& dotnet --list-runtimes 2>&1)) { W ("  " + $line) }
W "=== dotnet 版本 ==="
foreach ($line in (& dotnet --version 2>&1)) { W ("  " + $line) }

W "=== runtimeconfig.json ==="
foreach ($f in @('Monitoring.Api.runtimeconfig.json', 'Monitoring.Worker.runtimeconfig.json')) {
    $p = Join-Path $ApiDir $f
    if (Test-Path -LiteralPath $p) { W ("--- $f ---"); (Get-Content -LiteralPath $p -Raw -Encoding UTF8).Trim() | ForEach-Object { W $_ } }
}

W "=== 日志目录 ==="
foreach ($d in @('C:\SharePointMonitoring\Api\logs', 'C:\SharePointMonitoring\logs', 'C:\SharePointMonitoring\Worker\logs')) {
    if (Test-Path -LiteralPath $d) {
        $f = Get-ChildItem -LiteralPath $d -File -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending | Select-Object -First 1
        if ($f) {
            W ("{0}\{1} (最后写入 {2}，大小 {3} 字节)" -f $d, $f.Name, $f.LastWriteTime, $f.Length)
            Get-Content -LiteralPath $f.FullName -Tail 40 -Encoding UTF8 | ForEach-Object { W ("  " + $_) }
        }
    } else { W "$d 不存在" }
}

W "diag-apiservice-done"
