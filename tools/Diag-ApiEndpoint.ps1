<#
.SYNOPSIS
在中心服务器上以"临时端口 + 控制台输出重定向"启动 Monitoring.Api，逐个探测接口并回收。

.DESCRIPTION
用于定位"服务起来了但某些接口 500"：控制台会打印完整异常栈，便于与线上服务（stdout 不可见）对照。
注意：以 apphost（Monitoring.Api.exe）启动，使用自包含运行时；用 `dotnet <dll>` 会走机器共享框架
（本项目现场机器只装了 .NET 10，自包含发布是 net8.0），行为不同。

.EXAMPLE
.\Diag-ApiEndpoint.ps1 -ApiDir C:\SharePointMonitoring\Api -Port 5099
#>
[CmdletBinding()]
param(
    [string]$ApiDir = 'C:\SharePointMonitoring\Api',
    [int]$Port = 5099,
    [string[]]$Paths = @('/health', '/api/archive/policies', '/api/archive/open-audit/stats?windowHours=24'),
    [int]$WaitSeconds = 60,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\diag-apiendpoint.log'
)

$ErrorActionPreference = 'Continue'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}

$exe = Join-Path $ApiDir 'Monitoring.Api.exe'
if (-not (Test-Path -LiteralPath $exe)) { throw "找不到 apphost：$exe" }

$out = Join-Path $env:TEMP ("diag-api-{0}.out.log" -f $Port)
$err = Join-Path $env:TEMP ("diag-api-{0}.err.log" -f $Port)
$proc = Start-Process -FilePath $exe -WorkingDirectory $ApiDir -PassThru -WindowStyle Hidden `
    -ArgumentList @('--urls', "http://127.0.0.1:$Port") -RedirectStandardOutput $out -RedirectStandardError $err
W ("已启动 PID={0}（{1}，工作目录 {2}，端口 {3}）" -f $proc.Id, $exe, $ApiDir, $Port)

$deadline = (Get-Date).AddSeconds($WaitSeconds)
$up = $false
while ((Get-Date) -lt $deadline) {
    Start-Sleep -Seconds 2
    try {
        $r = Invoke-WebRequest -Uri "http://127.0.0.1:$Port/health" -UseBasicParsing -TimeoutSec 5 -SkipHttpErrorCheck
        if ($r.StatusCode -eq 200) { $up = $true; break }
    } catch { }
}
W ("健康检查：{0}" -f $(if ($up) { '通过' } else { '未通过（超时）' }))

foreach ($path in $Paths) {
    try {
        $r = Invoke-WebRequest -Uri "http://127.0.0.1:$Port$path" -UseBasicParsing -TimeoutSec 30 -SkipHttpErrorCheck
        $t = if ($r.Content -is [byte[]]) { [Text.Encoding]::UTF8.GetString($r.Content) } else { [string]$r.Content }
        W ("{0} => {1} | {2}" -f $path, $r.StatusCode, $t.Substring(0, [Math]::Min(300, $t.Length)))
    } catch {
        W ("{0} => 异常 {1}" -f $path, $_.Exception.Message)
    }
}

try { Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue } catch { }
Start-Sleep -Seconds 3
W "=== 控制台输出（尾部 120 行）==="
if (Test-Path -LiteralPath $out) {
    Get-Content -LiteralPath $out -Tail 120 -Encoding UTF8 | ForEach-Object { W ("  " + $_) }
}
W "=== 错误输出（尾部 40 行）==="
if (Test-Path -LiteralPath $err) {
    Get-Content -LiteralPath $err -Tail 40 -Encoding UTF8 | ForEach-Object { W ("  " + $_) }
}
W "diag-apiendpoint-done"
