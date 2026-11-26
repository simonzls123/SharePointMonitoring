<#
.SYNOPSIS
启动一个只做"网站集目录树采集"的 Agent（供管理中心"选择归档目录"用），采集完成后可保留常驻或手动停止。

.DESCRIPTION
目录树采集需要读配置库 SiteMap + 内容库 AllDocs/Lists，只有 Agent（archive_ro）有权限；中心没有农场 SQL 直读。
本脚本在 SP 服务器本地起一个专用 Agent 实例（SiteTree.Enabled=true，FastScan 关、不领任务），
让它在后台按 IntervalSeconds 周期采集。
#>
[CmdletBinding()]
param(
    [string]$SiteUrl = 'http://win-0hcos5to4j1/sites/ArchTest01',
    [string]$AgentRoot = 'C:\SharePointMonitoring',
    [string]$CenterBaseUrl = 'http://127.0.0.1:5000',
    [string]$SqlServer = '192.0.2.6',
    [string]$ConfigDb = 'SharePoint_Config_2016_1',
    [Parameter(Mandatory = $true)][string]$RoPassword,
    [int]$IntervalSeconds = 21600,
    [int]$MaxSites = 200,
    [int]$MaxFoldersPerSite = 5000,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\start-tree.log',
    [switch]$Stop
)
$ErrorActionPreference = 'Continue'
$somDir = Join-Path $AgentRoot 'AgentSom'
$cfgPath = Join-Path $somDir 'tree-agent.config.json'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}
if ($Stop) {
    foreach ($p in (Get-CimInstance Win32_Process -Filter "Name='Archive.Agent.exe'" -ErrorAction SilentlyContinue |
        Where-Object { $_.CommandLine -match 'tree-agent' })) {
        W ("停止目录树 Agent PID={0}" -f $p.ProcessId); Stop-Process -Id $p.ProcessId -Force -ErrorAction SilentlyContinue
    }
    W 'tree-collector-stop-done'; return
}
$roConn = "Server=$SqlServer;Database=$ConfigDb;User Id=archive_ro;Password=$RoPassword;TrustServerCertificate=True;Encrypt=True"
[ordered]@{
    AgentId = 'TREE-COLLECTOR'; MachineName = $env:COMPUTERNAME; SiteUrls = @($SiteUrl)
    CenterBaseUrl = $CenterBaseUrl; Token = 'demo-agent-token'; Version = '3.0.0-som-tree'
    FarmId = 'SP2019-FARM-01'; PollIntervalSeconds = 30; LeaseSeconds = 120; HeartbeatIntervalSeconds = 15
    WorkerLeaseSeconds = 60; WorkerSlots = 1; MaxConcurrentJobs = 0; ExecutionWindow = ''
    SharePointRoot = "$AgentRoot\sp-root"
    FastScan = [ordered]@{
        Enabled = $false; IntervalSeconds = 3600
        ConfigDbConnectionString = $roConn; SqlUser = 'archive_ro'; SqlPassword = $RoPassword
        CommandTimeoutSeconds = 900
    }
    SiteTree = [ordered]@{
        Enabled = $true; IntervalSeconds = $IntervalSeconds
        MaxSites = $MaxSites; MaxFoldersPerSite = $MaxFoldersPerSite
        FarmsWebAppHost = 'http://win-0hcos5to4j1'
    }
} | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $cfgPath -Encoding UTF8

foreach ($p in (Get-CimInstance Win32_Process -Filter "Name='Archive.Agent.exe'" -ErrorAction SilentlyContinue |
    Where-Object { $_.CommandLine -match 'tree-agent' })) {
    W ("清理旧实例 PID={0}" -f $p.ProcessId); Stop-Process -Id $p.ProcessId -Force -ErrorAction SilentlyContinue
}
$proc = Start-Process -FilePath (Join-Path $somDir 'Archive.Agent.exe') -ArgumentList @('--console', '--config', $cfgPath) `
    -WorkingDirectory $somDir -PassThru -WindowStyle Hidden -RedirectStandardOutput (Join-Path $somDir 'tree-agent.out.log')
W ("目录树 Agent 已启动 PID={0}（间隔 {1}s，站点上限 {2}，单站点目录上限 {3}）" -f $proc.Id, $IntervalSeconds, $MaxSites, $MaxFoldersPerSite)
W 'tree-collector-start-done'
