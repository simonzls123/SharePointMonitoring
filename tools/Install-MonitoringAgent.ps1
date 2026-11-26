<#
.SYNOPSIS
在任意服务器上安装监控 Agent（Windows 服务，自包含发布，无需预装 .NET 运行时）。

.DESCRIPTION
PRD 要求"每台服务器安装一个实体 Agent"。本脚本：
  1) 由参数生成 appsettings.json（AgentId / Token / 中心地址 / SQL 直写连接 / 6 个模块全开）
  2) sc create SharePointMonitoring.Agent（自启 + 失败自动重启），binPath 指向自包含的 appsettings 同目录 exe
  3) 起服务并回读事件日志与中心心跳

前置：先在中心预配节点与 token（tools\Provision-AgentNode.ps1）。

.EXAMPLE
.\Install-MonitoringAgent.ps1 -AgentId WIN-BTK47LMFDFJ -Token <64位> -CenterBaseUrl http://192.0.2.3:5000 `
    -IisLogDirectory 'C:\inetpub\logs\LogFiles' -UlsLogDirectory 'C:\Program Files\Common Files\Microsoft Shared\Web Server Extensions\16\LOGS'
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$AgentId,
    [Parameter(Mandatory = $true)][string]$Token,
    [string]$CenterBaseUrl = 'http://192.0.2.3:5000',
    [string]$InstallDir = 'C:\SharePointMonitoring\Agent',
    [string]$ServiceName = 'SharePointMonitoring.Agent',
    [string]$SqlConnectionString = 'Server=192.0.2.6;Database=SharePointMonitoring;User Id=spm_agent_min;Password=REPLACE_WITH_SECRET;TrustServerCertificate=True;Encrypt=True',
    [string]$IisLogDirectory = 'C:\inetpub\logs\LogFiles',
    [string]$UlsLogDirectory = 'C:\Program Files\Common Files\Microsoft Shared\Web Server Extensions\16\LOGS',
    [int]$InitialIisLookbackDays = 1,
    [int]$InitialUlsLookbackDays = 1,
    [long]$ServerId = 0,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\install-monitoring-agent.log'
)
$ErrorActionPreference = 'Stop'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}
trap { W ("!!! 异常: " + $_.Exception.Message); exit 1 }
Set-Content -LiteralPath $LogPath -Value ("# 安装监控 Agent " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8

$exe = Join-Path $InstallDir 'Monitoring.Agent.exe'
if (-not (Test-Path -LiteralPath $exe)) { throw "安装目录缺少自包含 exe：$exe" }
W ("主机 {0}，安装目录 {1}" -f $env:COMPUTERNAME, $InstallDir)

# 目录探测（缺目录会让对应模块直接失败，先报出来）
foreach ($p in @($IisLogDirectory, $UlsLogDirectory)) {
    W ("  路径检查 {0} -> {1}" -f $p, $(if (Test-Path -LiteralPath $p) { '存在' } else { '不存在（该模块会报错/跳过）' }))
}

$modules = [ordered]@{}
foreach ($m in @('IisTraffic', 'UlsErrors', 'WindowsEventLog', 'Performance', 'IisAppPools', 'WindowsServices')) {
    $modules[$m] = [ordered]@{ Enabled = $true; AllowRemoteOverride = $true }
}

$cfg = [ordered]@{
    Agent = [ordered]@{
        IngestTransport              = 'SqlStoredProcedure'
        SqlConnectionString          = $SqlConnectionString
        RequireSecureSqlTransport    = $false
        RequireIntegratedSqlSecurity = $false
        SqlCommandTimeoutSeconds     = 120
        DeliveryIdleDelayMilliseconds = 250
        ResourceLimits               = [ordered]@{
            Enabled                    = $true
            MemoryHardLimitMb          = 3072
            MemorySoftLimitMb          = 2816
            CpuHardLimitPercent        = 10
            CpuSoftLimitPercent        = 0
            MonitorIntervalSeconds     = 5
            FailStartupIfCannotApply   = $true
        }
        AgentSideAggregation         = $true
        InitialIisLookbackDays       = $InitialIisLookbackDays
        InitialUlsLookbackDays       = $InitialUlsLookbackDays
        BatchMaxLines                = 5000
        LogIdleDelayMilliseconds     = 1000
        LogDiscoveryIntervalSeconds  = 10
        CursorCheckpointIntervalSeconds = 5
        SpoolMaxFiles                = 0
        SpoolMaxBytes                = 0
        SpoolMinFreeBytes            = 5368709120
        SpoolRecoveryBatchSize       = 32
        UploadOfflineRetrySeconds    = 15
        CollectIntervalSeconds       = 60
        StateCollectionIntervalSeconds = 300
        Modules                      = $modules
        AgentId                      = $AgentId
        Token                        = $Token
        CenterBaseUrl                = $CenterBaseUrl
        ServerId                     = $ServerId
        IisLogDirectory              = $IisLogDirectory
        IisLogRecursive              = $true
        UlsLogDirectory              = $UlsLogDirectory
    }
    Logging = [ordered]@{ LogLevel = [ordered]@{ Default = 'Information'; 'Microsoft.Hosting.Lifetime' = 'Information' } }
}

$cfgPath = Join-Path $InstallDir 'appsettings.json'
if (Test-Path -LiteralPath $cfgPath) {
    $bak = "$cfgPath.bak-" + (Get-Date -Format 'yyyyMMdd-HHmmss')
    Copy-Item -LiteralPath $cfgPath -Destination $bak -Force
    W "已备份原配置 -> $bak"
}
$cfg | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $cfgPath -Encoding UTF8
W ("已写配置：AgentId={0} 中心={1} 模块={2} 个" -f $AgentId, $CenterBaseUrl, $modules.Count)

$existing = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($existing) {
    W ("服务已存在（{0}），停止并删除后重建" -f $existing.Status)
    Stop-Service -Name $ServiceName -Force -ErrorAction SilentlyContinue
    Start-Sleep -Seconds 3
    & sc.exe delete $ServiceName | ForEach-Object { W ("  sc> " + $_) }
    Start-Sleep -Seconds 3
}

$binPath = '"{0}"' -f $exe
W ("创建服务 {ServiceName}（自包含 exe 直接启动）")
& sc.exe create $ServiceName binPath= $binPath start= auto DisplayName= "SharePoint 监控 Agent" | ForEach-Object { W ("  sc> " + $_) }
& sc.exe description $ServiceName "SharePoint 监控 Agent：IIS/ULS/事件日志/性能计数器/应用池/服务状态采集，SQL TVP 直写中心库" | ForEach-Object { W ("  sc> " + $_) }
& sc.exe failure $ServiceName reset= 86400 actions= restart/60000/restart/60000/restart/60000 | ForEach-Object { W ("  sc> " + $_) }
& sc.exe start $ServiceName | ForEach-Object { W ("  sc> " + $_) }

Start-Sleep -Seconds 20
W ("服务状态：{0}" -f ((Get-Service -Name $ServiceName -ErrorAction SilentlyContinue).Status))
$p = Get-Process -Name 'Monitoring.Agent' -ErrorAction SilentlyContinue
if ($p) { W ("进程 Monitoring.Agent PID={0}" -f $p.Id) }

Start-Sleep -Seconds 30
$evts = Get-WinEvent -FilterHashtable @{ LogName = 'Application'; ProviderName = 'SharePointMonitoring.Agent'; StartTime = (Get-Date).AddMinutes(-2) } -MaxEvents 5 -ErrorAction SilentlyContinue
if ($evts) { foreach ($e in $evts) { W ("事件 [{0:HH:mm:ss}] {1}: {2}" -f $e.TimeCreated, $e.LevelDisplayName, (($e.Message -split "`r?`n")[0])) } }
else { W "近 2 分钟无 Agent 事件（心跳正常时通常也没有告警）" }

$stateDir = 'C:\ProgramData\SharePointMonitoring\Agent\state'
foreach ($f in @('identity.json', 'cursors.json', 'ulscursors.json')) {
    $fp = Join-Path $stateDir $f
    if (Test-Path -LiteralPath $fp) { W ("{0} 最后写入 {1:HH:mm:ss}" -f $f, (Get-Item -LiteralPath $fp).LastWriteTime) }
}
W "install-monitoring-agent-done"
