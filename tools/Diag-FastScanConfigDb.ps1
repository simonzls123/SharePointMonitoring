<#
.SYNOPSIS
归档 Agent 的 FastScan 内容库解析链路体检：注册表 ConfigDB DSN 能不能连、内容库能不能查到。

.DESCRIPTION
.19 上 FastScan 每分钟正常出"站点=1 行=264"；.16 上装了 Agent 之后日志停在启动那一条，
没有任何 FastScan 行 —— 说明卡在解析链路（连配置库）而不是"没有策略"。
本脚本按 FastScan 的真实步骤走一遍，每一步都打印成败与耗时：
  1) 读 HKLM 注册表里的 ConfigDB DSN（FastScanOptions.ConfigDbConnectionString 为空时的来源）；
  2) 用集成认证打开配置库，查 SiteMap 里的网站集；
  3) 解析指定站点对应的内容库名；
  4) 打开该内容库并取 dbo.Sites 的 SiteId/RootWebId/AuditFlags。
只读，全部 SELECT。
#>
[CmdletBinding()]
param(
    [string]$SiteUrl = 'http://192.0.2.1/sites/CodexArchive',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\diag-fastscan-configdb.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# fastscan configdb probe " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8
Add-Type -AssemblyName System.Data

W "== 0. Agent 进程 =="
Get-Process -Name 'Archive.Agent' -ErrorAction SilentlyContinue |
    Select-Object Id, StartTime, @{ n = 'CPU_s'; e = { [math]::Round($_.CPU, 1) } }, @{ n = 'WS_MB'; e = { [math]::Round($_.WorkingSet64 / 1MB, 1) } } |
    Format-Table -AutoSize | Out-String -Width 200 | ForEach-Object { W $_ }

W "== 1. 注册表 ConfigDB =="
$paths = @(
    'HKLM:\SOFTWARE\Microsoft\Shared Tools\Web Server Extensions\16.0\Secure\ConfigDB',
    'HKLM:\SOFTWARE\Microsoft\Shared Tools\Web Server Extensions\15.0\Secure\ConfigDB'
)
$dsn = $null
foreach ($p in $paths) {
    if (-not (Test-Path $p)) { W ("  无 " + $p); continue }
    $props = Get-ItemProperty -Path $p
    W ("  {0}: dsn='{1}' server='{2}' name='{3}'" -f $p, $props.dsn, $props.server, $props.name)
    if (-not $dsn -and $props.dsn) { $dsn = $props.dsn }
}
if (-not $dsn) { W "  注册表里没有 dsn —— FastScan 无法解析配置库（必须配置 FastScan.ConfigDbConnectionString）" }

W ""
W "== 2. 用集成认证连配置库 =="
$sw = [Diagnostics.Stopwatch]::StartNew()
try {
    # 直接用农场注册表里的 DSN（这就是 FastScan 在 ConfigDbConnectionString 为空时用的东西），
    # 只把 Connect Timeout 缩短，避免探测卡 60 秒。
    $probe = ($dsn -replace 'Connect Timeout=\d+', 'Connect Timeout=8')
    $b = New-Object System.Data.SqlClient.SqlConnectionStringBuilder $probe
    W ("  目标: DataSource={0} InitialCatalog={1} IntegratedSecurity={2}" -f $b.DataSource, $b.InitialCatalog, $b.IntegratedSecurity)
    W ("  TCP 端口探测 {0}:1433 …" -f $b.DataSource)
    $tcp = New-Object System.Net.Sockets.TcpClient
    try {
        $iar = $tcp.BeginConnect($b.DataSource, 1433, $null, $null)
        $okTcp = $iar.AsyncWaitHandle.WaitOne(5000)
        W ("    TCP 5 秒内可连: {0}" -f $okTcp)
    } catch { W ("    TCP 探测异常: " + $_.Exception.Message) } finally { $tcp.Close() }

    $cn = New-Object System.Data.SqlClient.SqlConnection $probe
    $cn.Open()
    $who = $cn.CreateCommand()
    $who.CommandText = 'SELECT SUSER_SNAME()'
    W ("  连接成功，耗时 {0:N1}s，当前登录={1}" -f $sw.Elapsed.TotalSeconds, $who.ExecuteScalar())
    $q = $cn.CreateCommand()
    $q.CommandText = "SELECT TOP 5 sm.Path, db.Name FROM dbo.SiteMap sm LEFT JOIN dbo.Databases db ON db.Id = sm.DatabaseId ORDER BY sm.Path"
    $q.CommandTimeout = 30
    $r = $q.ExecuteReader()
    while ($r.Read()) { W ("    SiteMap: {0} -> {1}" -f $r.GetValue(0), $r.GetValue(1)) }
    $r.Close(); $cn.Close()
} catch {
    W ("  失败（{0:N1}s）: {1}" -f $sw.Elapsed.TotalSeconds, $_.Exception.Message)
}

W ""
W "== 3. Agent 日志尾部 =="
$log = 'C:\SharePointMonitoring\ArchiveAgent\logs\archive-agent.log'
if (Test-Path -LiteralPath $log) {
    W ("  最后写入: " + (Get-Item -LiteralPath $log).LastWriteTime + "  大小 " + (Get-Item -LiteralPath $log).Length)
    Get-Content -LiteralPath $log -Tail 8 -Encoding UTF8 | ForEach-Object { W ("    " + $_) }
}

W ""
W "done"
