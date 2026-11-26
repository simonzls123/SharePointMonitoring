<#
.SYNOPSIS
在服务器上用一个**临时测试库**把中心 API 跑起来，直接调某个接口，拿服务端真实异常。

.DESCRIPTION
集成测试里 `GET /api/archive/policies` 返回 500，但线上中心（同一份代码）返回 200 ——
说明是"全新迁移出来的库"上才炸。测试宿主把异常吞在 HttpClient 里看不到堆栈，所以用这个脚本：
  ① 建临时库（SPM_Diag_<时间戳>）；
  ② 用环境变量配置（AutoMigrate=true + SeedDemo=true）启动 API，监听 127.0.0.1:5099；
  ③ 轮询 /health，然后请求指定接口，打印状态码与响应体；
  ④ 结束进程并打印 API 控制台日志尾部（含异常堆栈）；
  ⑤ 可选 -DropDatabase 清理临时库。

.EXAMPLE
.\tools\Run-OnSharePoint.ps1 -ScriptPath .\tools\Diag-ApiOnTempDb.ps1 `
  -ScriptArguments '-Path /api/archive/policies' -RemoteHost WIN-0HCOS5TO4J1 `
  -LogFile C:\SharePointMonitoring\tools\diag-api-tempdb.log -LogDoneMarker diag-api-tempdb-done
#>
[CmdletBinding()]
param(
    [string]$Path = '/api/archive/policies',
    [string]$Server = '192.0.2.6',
    [int]$Port = 5099,
    [string]$ApiDll = 'C:\SharePointMonitoring\_src\src\Monitoring.Api\bin\Release\net10.0\Monitoring.Api.dll',
    [string]$DotnetExe = 'C:\Program Files\dotnet\dotnet.exe',
    [switch]$DropDatabase,
    [int]$HealthWaitSeconds = 90,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\diag-api-tempdb.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# diag-api-tempdb " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8
Add-Type -AssemblyName System.Data

$dbName = "SPM_Diag_" + (Get-Date -Format 'yyyyMMddHHmmss')
$master = "Server=$Server;Database=master;Integrated Security=True;Encrypt=False;TrustServerCertificate=True"
try {
    $cn = New-Object System.Data.SqlClient.SqlConnection $master; $cn.Open()
    $cmd = $cn.CreateCommand(); $cmd.CommandText = "IF DB_ID(N'$dbName') IS NULL CREATE DATABASE [$dbName]"; $cmd.ExecuteNonQuery() | Out-Null
    $cn.Close(); W ("已建临时库 $dbName")
} catch { W ("!!! 建库失败: " + $_.Exception.Message); W 'diag-api-tempdb-done'; exit 1 }

$apiOut = 'C:\SharePointMonitoring\tools\diag-api-tempdb.console.log'
Remove-Item -LiteralPath $apiOut -Force -ErrorAction SilentlyContinue
$env:Monitoring__ConnectionString = "Server=$Server;Database=$dbName;Integrated Security=True;Encrypt=False;TrustServerCertificate=True"
$env:Monitoring__Provider = 'sqlserver'
$env:Monitoring__AutoMigrate = 'true'
$env:Monitoring__SeedDemo = 'true'
$env:ASPNETCORE_ENVIRONMENT = 'Development'
$env:ASPNETCORE_URLS = "http://127.0.0.1:$Port"
$env:Archive__SharePointRoot = Join-Path $env:TEMP ("diagsp_" + $dbName)
$env:Archive__StorageRoot = Join-Path $env:TEMP ("diagstore_" + $dbName)

W ("启动 API（库=$dbName，端口=$Port）…")
$proc = Start-Process -FilePath $DotnetExe -ArgumentList @($ApiDll) -PassThru -RedirectStandardOutput $apiOut -RedirectStandardError ($apiOut + '.err') -WindowStyle Hidden
$ready = $false
$deadline = (Get-Date).AddSeconds($HealthWaitSeconds)
while ((Get-Date) -lt $deadline) {
    Start-Sleep -Seconds 2
    if ($proc.HasExited) { W ("!!! API 进程已退出，退出码 " + $proc.ExitCode); break }
    # 只要拿到任何 HTTP 响应就算"已监听"：冷启动要先跑完"建表 + 47 个迁移脚本 + 演示数据"，
    # 实测首次启动要 5-6 分钟（生产全新库同理），所以不能只看 2xx。
    try { $h = Invoke-WebRequest -Uri ("http://127.0.0.1:$Port/health") -UseBasicParsing -TimeoutSec 5 -SkipHttpErrorCheck; if ($h) { $ready = $true; break } } catch { }
}
W ("API 就绪 = $ready")

if ($ready) {
    try {
        $r = Invoke-WebRequest -Uri ("http://127.0.0.1:$Port" + $Path) -UseBasicParsing -TimeoutSec 60 -SkipHttpErrorCheck
        W ("GET " + $Path + " -> " + [int]$r.StatusCode + "（长度 " + $r.RawContentLength + "）")
        if ([int]$r.StatusCode -ge 400) { W ('  响应体: ' + ($r.Content.Substring(0, [Math]::Min(400, $r.Content.Length)))) }
    } catch { W ("!!! 请求失败: " + $_.Exception.Message) }
}

try { if (-not $proc.HasExited) { $proc.Kill(); $proc.WaitForExit(15000) | Out-Null } } catch { }
W ''
W '== API 控制台日志（尾部 80 行；含异常堆栈）=='
foreach ($f in @($apiOut, $apiOut + '.err')) {
    if (Test-Path -LiteralPath $f) {
        W ("--- $f ---")
        Get-Content -LiteralPath $f -Encoding UTF8 -ErrorAction SilentlyContinue | Select-Object -Last 80 | ForEach-Object { W ('  ' + $_) }
    }
}

if ($DropDatabase) {
    try {
        $cn = New-Object System.Data.SqlClient.SqlConnection $master; $cn.Open()
        $cmd = $cn.CreateCommand(); $cmd.CommandText = "ALTER DATABASE [$dbName] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [$dbName]"; $cmd.ExecuteNonQuery() | Out-Null
        $cn.Close(); W ("已删除临时库 $dbName")
    } catch { W ("删库失败（可忽略）: " + $_.Exception.Message) }
} else { W ("临时库保留：$dbName（如需清理：-DropDatabase）") }
W 'diag-api-tempdb-done'
