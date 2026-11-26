<#
.SYNOPSIS
在农场机器上跑单元测试（本机 SDK 是 9，net10 测试项目只能在服务器上构建运行）。

.DESCRIPTION
本机 dotnet SDK 为 9.0.x，Monitoring.Api.Tests / 采集器相关测试目标 net10.0，
本地 `dotnet test` 直接 NETSDK1045 失败。本脚本在服务器上对 `_src` 里的测试项目跑指定过滤条件。

集成测试需要真实 SQL Server 凭据（tests/TestSqlServer.cs 的解析顺序：
SP_TEST_SQL_CS → SP_DB_SERVER/SP_DB_USER/SP_DB_PASSWORD → tests/.test-secrets.json），
没有凭据时**整批 Archive*/Api* 集成测试会全部 FAIL**（报"缺少测试 SQL Server 凭据"），
看起来像"功能全坏"——实际是测试环境没配。
本脚本默认用**集成认证**（在服务器上以农场账号跑，就是 sysadmin）拼出 SP_TEST_SQL_CS，
既不需要新增 SQL 登录，也不落任何密码。

.EXAMPLE
.\tools\Run-OnSharePoint.ps1 -ScriptPath .\tools\Run-FarmTests.ps1 `
  -ScriptArguments '-Filter SqlCollector' -RemoteHost WIN-0HCOS5TO4J1 `
  -LogFile C:\SharePointMonitoring\tools\run-farm-tests.log -LogDoneMarker run-farm-tests-done
#>
[CmdletBinding()]
param(
    [string]$Project = 'C:\SharePointMonitoring\_src\tests\Monitoring.Api.Tests\Monitoring.Api.Tests.csproj',
    # Archive.Core.Tests 目标 net8.0，而农场只装了 .NET 10 运行时 → 测试宿主起不来
    # （You must install or update .NET to run this application）。
    # 加这个开关就设 DOTNET_ROLL_FORWARD=LatestMajor，用现有更高版本运行时跑（标准逃生口）。
    [switch]$RollForward,
    [string]$Filter = '',
    [string]$Configuration = 'Release',
    # 集成测试用的 SQL 实例（集成认证）。留空则用下面的默认值。
    [string]$TestSqlServer = '192.0.2.6',
    # 需要用户名/密码方式时传完整连接串；默认空 = 用集成认证（推荐，不落密码）。
    [string]$TestSqlConnectionString = '',
    # 输出每个用例的失败详情（排查"整批 FAIL"必看：默认 -v q 只有一行 [FAIL]，看不到异常消息）
    [switch]$Detail,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\run-farm-tests.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# run-farm-tests " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " filter=" + $Filter + " host=" + $env:COMPUTERNAME) -Encoding UTF8

if ($TestSqlConnectionString) {
    $env:SP_TEST_SQL_CS = $TestSqlConnectionString
    W ("已设置 SP_TEST_SQL_CS（自定义连接串，长度 " + $TestSqlConnectionString.Length + "）")
} elseif ($TestSqlServer) {
    $env:SP_TEST_SQL_CS = "Server=$TestSqlServer;Database=master;Integrated Security=True;Encrypt=False;TrustServerCertificate=True"
    W ("已设置 SP_TEST_SQL_CS（集成认证 -> $TestSqlServer，当前身份 " + [System.Security.Principal.WindowsIdentity]::GetCurrent().Name + "）")
}

if (-not (Test-Path -LiteralPath $Project)) { W ("!!! 找不到测试项目: " + $Project); W 'run-farm-tests-done'; exit 1 }
if ($RollForward) {
    $env:DOTNET_ROLL_FORWARD = 'LatestMajor'
    W '已设置 DOTNET_ROLL_FORWARD=LatestMajor（用更高版本运行时跑较低目标框架的测试）'
}
$args = @('test', $Project, '-c', $Configuration, '--nologo', '-v', 'q')
if ($Detail) { $args += @('--logger', 'console;verbosity=detailed') }
if ($Filter) { $args += @('--filter', $Filter) }
W ('dotnet ' + ($args -join ' '))
& dotnet @args 2>&1 | ForEach-Object { W ("  " + $_) }
W ("dotnet test 退出码 " + $LASTEXITCODE)
W 'run-farm-tests-done'
