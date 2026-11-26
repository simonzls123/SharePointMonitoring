<#
.SYNOPSIS
在目标服务器上把预投放的归档 Agent 二进制铺到安装目录（服务运行中会锁定 exe，必须先停服务）。

.DESCRIPTION
用于第二台及以后的服务器：另一台机器构建好的产物先放到 <StageDir>（UNC/本地都行），
本脚本：停服务 → 备份安装目录 → robocopy 复制运行文件（保留现场 archiveagent.config.json）
→ 补 StorageRootFallbacks → 起服务 → 回读日志尾部与心跳。
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$StageDir,
    [string]$InstallDir = 'C:\SharePointMonitoring\ArchiveAgent',
    [string]$ServiceName = 'SharePointArchiveAgent',
    [string]$FallbackRoot = 'C:\SharePointMonitoring\Archive',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\deploy-archive-agent-stage.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value ("[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m) -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# 铺归档 Agent " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8

if (-not (Test-Path -LiteralPath (Join-Path $StageDir 'Archive.Agent.exe'))) { throw "StageDir 缺少 Archive.Agent.exe: $StageDir" }

W ("停止服务 " + $ServiceName)
Stop-Service -Name $ServiceName -Force -ErrorAction SilentlyContinue
for ($i = 0; $i -lt 30; $i++) {
    $s = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
    if (-not $s -or $s.Status -eq 'Stopped') { break }
    Start-Sleep -Seconds 1
}
$ps = Get-Process -Name 'Archive.Agent' -ErrorAction SilentlyContinue
if ($ps) { W "  进程仍在，强制结束"; $ps | Stop-Process -Force; Start-Sleep -Seconds 3 }
W ("  服务状态：" + (Get-Service -Name $ServiceName -ErrorAction SilentlyContinue).Status)

$ts = Get-Date -Format 'yyyyMMdd-HHmmss'
Copy-Item -LiteralPath $InstallDir -Destination "$InstallDir.bak-$ts" -Recurse -Force -ErrorAction SilentlyContinue
W ("  已备份 -> " + "$InstallDir.bak-$ts")

$cfg = Join-Path $InstallDir 'archiveagent.config.json'
$cfgKeep = Join-Path $env:TEMP ("aa-$ts.json")
if (Test-Path -LiteralPath $cfg) { Copy-Item -LiteralPath $cfg -Destination $cfgKeep -Force }
& robocopy $StageDir $InstallDir /E /XF 'archiveagent.config.json' '*.out.log' /XD logs /NFL /NDL /NJH /NJS /NP | Out-Null
W ("  robocopy 退出码 " + $LASTEXITCODE)
if (Test-Path -LiteralPath $cfgKeep) { Copy-Item -LiteralPath $cfgKeep -Destination $cfg -Force }

if (Test-Path -LiteralPath $cfg) {
    $j = Get-Content -LiteralPath $cfg -Raw -Encoding UTF8 | ConvertFrom-Json
    $cur = @()
    if ($j.PSObject.Properties.Name -contains 'StorageRootFallbacks') { $cur = @($j.StorageRootFallbacks) }
    if ($cur -notcontains $FallbackRoot) {
        if ($j.PSObject.Properties.Name -contains 'StorageRootFallbacks') { $j.StorageRootFallbacks = @($cur + $FallbackRoot) }
        else { $j | Add-Member -NotePropertyName StorageRootFallbacks -NotePropertyValue @($FallbackRoot) }
        $j | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $cfg -Encoding UTF8
        W ("  配置补 StorageRootFallbacks=" + $FallbackRoot)
    }
    $v = Get-Content -LiteralPath $cfg -Raw -Encoding UTF8 | ConvertFrom-Json
    W ("  AgentId=" + $v.AgentId + " 站点=" + (@($v.SiteUrls) -join ',') + " 回退根=" + (@($v.StorageRootFallbacks) -join ','))
}

Start-Service -Name $ServiceName -ErrorAction SilentlyContinue
Start-Sleep -Seconds 15
W ("  服务状态：" + (Get-Service -Name $ServiceName -ErrorAction SilentlyContinue).Status)
$log = Join-Path $InstallDir 'logs\archive-agent.log'
if (Test-Path -LiteralPath $log) {
    W "  --- 日志尾部 ---"
    Get-Content -LiteralPath $log -Tail 6 -Encoding UTF8 | ForEach-Object { W ("    " + $_) }
}
W "deploy-archive-agent-stage-done"
