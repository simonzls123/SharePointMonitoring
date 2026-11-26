<#
.SYNOPSIS
把归档 Agent（Archive.Agent.exe）安装成 Windows 服务，常驻运行（可多服务器各装一份）。

.DESCRIPTION
顺序：停/删旧服务 → 建干净安装目录（只搬运行文件，不带测试配置/日志）
→ 写 archiveagent.config.json → sc create（自动启动 + 失败自动重启）→ 起服务 → 验证状态与本机心跳。

为什么必须做成服务：
  归档 Agent 之前用控制台方式手工启动，会话一断就停（现场实测：心跳停在 4 小时前、待办任务不再消费）。
  PRD 要求“每台服务器安装一个实体 Agent、多台并行”，必须以服务方式常驻。

.EXAMPLE
.\Install-ArchiveAgentService.ps1 -RunAsPassword <口令>
#>
[CmdletBinding()]
param(
    [string]$InstallDir = 'C:\SharePointMonitoring\ArchiveAgent',
    [string]$SourceDir = 'C:\SharePointMonitoring\AgentSom',
    [string]$ConfigFile = 'C:\SharePointMonitoring\AgentSom\dp-agent1.config.json',
    [string]$ServiceName = 'SharePointArchiveAgent',
    [string]$DisplayName = 'SharePoint 归档 Agent',
    [string]$RunAsUser = 'CONTOSO\svc-monitoring',
    [Parameter(Mandatory = $true)][string]$RunAsPassword,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\install-archive-agent.log'
)

$ErrorActionPreference = 'Continue'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}
Set-Content -LiteralPath $LogPath -Value ("# 安装归档 Agent 服务 " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8

if (-not (Test-Path -LiteralPath (Join-Path $SourceDir 'Archive.Agent.exe'))) { throw "源目录缺少 Archive.Agent.exe: $SourceDir" }
if (-not (Test-Path -LiteralPath $ConfigFile)) { throw "配置文件不存在: $ConfigFile" }

# 1) 清理旧服务
$existing = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($existing) {
    W "发现已存在的服务 $ServiceName（状态 $($existing.Status)），先停止并删除"
    Stop-Service -Name $ServiceName -Force -ErrorAction SilentlyContinue
    Start-Sleep -Seconds 3
    & sc.exe delete $ServiceName | ForEach-Object { W "  sc> $_" }
    Start-Sleep -Seconds 3
}

# 2) 干净安装目录（只带运行文件）
W "准备安装目录 $InstallDir（只搬运行文件，不带测试配置/日志）"
New-Item -ItemType Directory -Path $InstallDir -Force | Out-Null
& robocopy $SourceDir $InstallDir /E /XF *.config.json *.out.log *.log /XD logs /NFL /NDL /NJH /NJS /NP | Out-Null
W ("robocopy 退出码 {0}（0-7 为成功）" -f $LASTEXITCODE)

# 3) 写标准配置（exe 同目录的 archiveagent.config.json；服务里只用 --config 指向它，多实例可各带一份）
$cfgDst = Join-Path $InstallDir 'archiveagent.config.json'
Copy-Item -LiteralPath $ConfigFile -Destination $cfgDst -Force
$cfg = Get-Content -LiteralPath $cfgDst -Raw -Encoding UTF8 | ConvertFrom-Json
W ("配置：AgentId={0} 版本={1} 站点数={2} 中心={3} 槽位={4}" -f $cfg.AgentId, $cfg.Version, @($cfg.SiteUrls).Count, $cfg.CenterBaseUrl, $cfg.WorkerSlots)

$exe = Join-Path $InstallDir 'Archive.Agent.exe'

# 4) 创建服务（自动启动 + 失败重启）
$binPath = '"{0}" --config "{1}"' -f $exe, $cfgDst
W "创建服务 $ServiceName（以 $RunAsUser 运行）"
& sc.exe create $ServiceName binPath= $binPath obj= $RunAsUser password= $RunAsPassword start= auto DisplayName= $DisplayName |
    ForEach-Object { W ("  sc> " + $_) }
& sc.exe description $ServiceName "SharePoint 归档 Agent：从中心拉取归档任务，执行归档/还原（配置同目录 archiveagent.config.json）" |
    ForEach-Object { W ("  sc> " + $_) }
& sc.exe failure $ServiceName reset= 86400 actions= restart/60000/restart/60000/restart/60000 |
    ForEach-Object { W ("  sc> " + $_) }

# 5) 启动 + 观察
W "启动服务"
& sc.exe start $ServiceName | ForEach-Object { W ("  sc> " + $_) }
Start-Sleep -Seconds 20
$svc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
W ("服务状态：{0}" -f ($(if ($svc) { $svc.Status } else { 'NotFound' })))
$proc = Get-Process -Name 'Archive.Agent' -ErrorAction SilentlyContinue
if ($proc) { $proc | ForEach-Object { W ("进程 Archive.Agent PID={0} 启动={1}" -f $_.Id, $_.StartTime) } } else { W "未见 Archive.Agent 进程" }

Start-Sleep -Seconds 20
$mon = $null
try {
    $mon = Invoke-RestMethod -Uri 'http://127.0.0.1:5000/api/archive/agents/monitor' -Headers @{ 'X-User' = 'install-check'; 'X-Role' = 'SystemAdmin' } -TimeoutSec 20
} catch { W ("读取 agents/monitor 失败: " + $_.Exception.Message) }
if ($mon) {
    foreach ($a in $mon.agents) {
        W ("中心看到的 Agent：{0} 状态={1} alive={2} 心跳龄={3}s 版本={4} 槽位={5} 绑定站点={6}" -f `
            $a.agentId, $a.status, $a.alive, $a.heartbeatAgeSeconds, $a.version, @($a.workers).Count, (@($a.sites) -join ','))
    }
}
$logDir = Join-Path $InstallDir 'logs'
if (Test-Path -LiteralPath $logDir) {
    $last = Get-ChildItem -LiteralPath $logDir -File | Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if ($last) {
        W ("本地日志 {0}（最后写入 {1}）" -f $last.Name, $last.LastWriteTime)
        Get-Content -LiteralPath $last.FullName -Tail 12 -ErrorAction SilentlyContinue | ForEach-Object { W ("    " + $_) }
    }
}
W "卸载方式：sc.exe stop $ServiceName; sc.exe delete $ServiceName"
W "install-archive-agent-done"
