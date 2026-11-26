<#
.SYNOPSIS
监控 Agent（Windows 服务 SharePointMonitoring.Agent）就地升级。

.DESCRIPTION
顺序：停服务 → 等进程退出 → 整目录备份 Agent.bak-<时间戳> → 保存现场 appsettings*.json
→ 铺新发布文件（robocopy /E，不删现场多余文件）→ 还原现场 appsettings → 起服务 → 观察事件日志。

关键：**现场 appsettings.json 里有 AgentId/Token/中心地址/SQL 连接串**，绝不能被发布包的模板覆盖。

.EXAMPLE
.\Deploy-Agent.ps1 -StageDir C:\SharePointMonitoring\stage-agent-20260922
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$StageDir,
    [string]$AgentDir = 'C:\SharePointMonitoring\Agent',
    [string]$ServiceName = 'SharePointMonitoring.Agent',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\deploy-agent.log',
    [int]$ObserveSeconds = 100
)

$ErrorActionPreference = 'Continue'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}

if (-not (Test-Path -LiteralPath $StageDir)) { throw "发布目录不存在: $StageDir" }
if (-not (Test-Path -LiteralPath (Join-Path $StageDir 'Monitoring.Agent.dll'))) { throw "发布目录缺少 Monitoring.Agent.dll: $StageDir" }
$ts = Get-Date -Format 'yyyyMMdd-HHmmss'
$backup = "$AgentDir.bak-$ts"

# 1) 停服务
W "停止服务 $ServiceName"
try { Stop-Service -Name $ServiceName -Force -ErrorAction Stop; W "已发送停止" } catch { W "停止失败: $($_.Exception.Message)" }
for ($i = 0; $i -lt 30; $i++) {
    $svc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
    if (-not $svc -or $svc.Status -eq 'Stopped') { break }
    Start-Sleep -Seconds 1
}
$svc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
W ("服务状态: {0}" -f ($(if ($svc) { $svc.Status } else { 'NotFound' })))

# 2) 备份 + 保存现场配置
W "备份 $AgentDir -> $backup"
try {
    Copy-Item -LiteralPath $AgentDir -Destination $backup -Recurse -Force -ErrorAction Stop
    W "备份完成"
} catch { W "备份失败: $($_.Exception.Message)" }

$preserve = New-Object System.Collections.ArrayList
foreach ($f in @('appsettings.json', 'appsettings.Development.json')) {
    $p = Join-Path $AgentDir $f
    if (Test-Path -LiteralPath $p) {
        $dst = Join-Path $env:TEMP ("keep-" + $ts + "-" + $f)
        Copy-Item -LiteralPath $p -Destination $dst -Force
        [void]$preserve.Add(@{ Name = $f; Temp = $dst })
        W "已保存现场配置 $f"
    }
}

# 3) 铺新文件
W "铺新文件 $StageDir -> $AgentDir"
& robocopy $StageDir $AgentDir /E /NFL /NDL /NJH /NJS /NP | Out-Null
W ("robocopy 退出码 {0}（0-7 为成功）" -f $LASTEXITCODE)

# 4) 还原现场配置
foreach ($item in $preserve) {
    Copy-Item -LiteralPath $item.Temp -Destination (Join-Path $AgentDir $item.Name) -Force
    W ("已还原现场配置 " + $item.Name)
}

# 5) 起服务
W "启动服务 $ServiceName"
try { Start-Service -Name $ServiceName -ErrorAction Stop; W "已发送启动" } catch { W "启动失败: $($_.Exception.Message)" }
Start-Sleep -Seconds 5
$svc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
W ("服务状态: {0}" -f ($(if ($svc) { $svc.Status } else { 'NotFound' })))

# 6) 观察：不再出现“心跳上报失败”，且 identity.json 时间戳推进
W ("观察 {0} 秒（等待心跳 + 采集恢复）" -f $ObserveSeconds)
$warnBefore = (Get-Date).AddSeconds(-10)
Start-Sleep -Seconds $ObserveSeconds
$svc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
W ("观察结束，服务状态: {0}" -f ($(if ($svc) { $svc.Status } else { 'NotFound' })))
$evts = Get-WinEvent -FilterHashtable @{ LogName = 'Application'; ProviderName = 'SharePointMonitoring.Agent'; StartTime = $warnBefore } -MaxEvents 5 -ErrorAction SilentlyContinue
if ($evts) {
    foreach ($e in $evts) { W ("新事件 [{0:HH:mm:ss}] {1}: {2}" -f $e.TimeCreated, $e.LevelDisplayName, (($e.Message -split "`r?`n")[0])) }
} else { W "观察期内没有新的 Agent 事件（说明心跳正常）" }

$idFile = 'C:\ProgramData\SharePointMonitoring\Agent\state\identity.json'
if (Test-Path -LiteralPath $idFile) { W ("identity.json 最后写入 {0:yyyy-MM-dd HH:mm:ss}" -f (Get-Item -LiteralPath $idFile).LastWriteTime) }
$cur = 'C:\ProgramData\SharePointMonitoring\Agent\state\cursors.json'
if (Test-Path -LiteralPath $cur) { W ("cursors.json 最后写入 {0:yyyy-MM-dd HH:mm:ss}" -f (Get-Item -LiteralPath $cur).LastWriteTime) }

W "回滚方式：停服务 → Remove-Item $AgentDir -Recurse -Force → Move-Item $backup $AgentDir → 起服务"
W "deploy-agent-done"
