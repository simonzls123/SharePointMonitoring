<#
.SYNOPSIS
PRD v3 A22 演练：Archive.Agent 二进制"部署新版 → 回退旧版"（在 SharePoint 服务器本地执行）。

.DESCRIPTION
1) 把现有 Agent 包备份为 <Name>.bak-<ts>（旧版）；
2) 复制出 <Name>.new 并改 config 的 Version 为 -NewVersion，控制台方式启动，观测中心心跳里的 agentVersion；
3) 停止新版 → 用备份包恢复（回退）→ 再次启动，确认中心看到的版本回到旧值；
4) 停止并清理（保留 .bak 作为回退包）。
中心观测通过 http://127.0.0.1:<CenterPort>/api/agents 完成，脚本自身输出即证据。
#>
[CmdletBinding()]
param(
    [string]$BaseDir = 'C:\SharePointMonitoring',
    [string]$AgentDirName = 'AgentDual',
    [string]$AgentId = 'WIN-APP02',
    [string]$NewVersion = '3.0.1',
    [int]$CenterPort = 5000,
    [string]$CenterBaseUrl = 'http://192.0.2.3:5000',
    [int]$WaitSeconds = 45,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\drill-agent-rollback.log'
)

$ErrorActionPreference = 'Continue'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}

$root = [System.IO.Path]::GetFullPath($BaseDir).TrimEnd('\')
function Assert-UnderRoot([string]$p) {
    $full = [System.IO.Path]::GetFullPath($p).TrimEnd('\')
    if (-not $full.StartsWith($root + '\', [StringComparison]::OrdinalIgnoreCase)) { throw "拒绝操作 $root 之外：$full" }
    return $full
}
function Get-CenterAgentVersion([string]$agentId) {
    try {
        $j = Invoke-RestMethod -Uri "http://127.0.0.1:$CenterPort/api/agents" -TimeoutSec 20
        $row = @($j.items | Where-Object { $_.serverName -eq $agentId -or $_.agentId -eq $agentId }) | Select-Object -First 1
        if (-not $row) { return '(未找到)' }
        return ("{0} / 心跳 {1}" -f $row.agentVersion, $row.lastHeartbeat)
    } catch { return "查询失败：$($_.Exception.Message)" }
}
function Start-Agent([string]$dir) {
    $exe = Join-Path $dir 'Archive.Agent.exe'
    $cfg = Join-Path $dir 'archiveagent.config.json'
    $out = Join-Path $dir 'drill.out.log'
    $p = Start-Process -FilePath $exe -ArgumentList @('--console', '--config', $cfg) -WorkingDirectory $dir -PassThru -WindowStyle Hidden -RedirectStandardOutput $out
    W ("启动 Agent（{0}）PID={1}，版本配置={2}" -f $dir, $p.Id,
        ((Get-Content -LiteralPath $cfg -Raw | ConvertFrom-Json).Version))
    return $p
}
function Wait-Version([string]$agentId, [string]$expect) {
    $deadline = (Get-Date).AddSeconds($WaitSeconds)
    while ((Get-Date) -lt $deadline) {
        Start-Sleep -Seconds 5
        $v = Get-CenterAgentVersion $agentId
        if ($v -like "$expect*") { return $v }
    }
    return Get-CenterAgentVersion $agentId
}

$src = Assert-UnderRoot (Join-Path $BaseDir $AgentDirName)
if (-not (Test-Path -LiteralPath (Join-Path $src 'Archive.Agent.exe'))) { throw "找不到 Agent 包：$src" }
$ts = Get-Date -Format 'yyyyMMdd-HHmmss'
$bak = Join-Path $BaseDir "$AgentDirName.bak-$ts"
$new = Join-Path $BaseDir "$AgentDirName.new"

W "=== 0) 演练前：中心看到的 $AgentId 版本 ==="
W ("   " + (Get-CenterAgentVersion $AgentId))

W "=== 1) 备份旧版包 → $bak ==="
$rc = @($src, $bak, '/E', '/NFL', '/NDL', '/NJH', '/NJS', '/R:2', '/W:2')
& robocopy @rc | Out-Null
W ("robocopy 退出码 {0}（0-7 成功）" -f $LASTEXITCODE)

W "=== 2) 部署新版（Version=$NewVersion）→ $new ==="
if (Test-Path -LiteralPath $new) { W "$new 已存在，复用并覆盖" }
$rc2 = @($src, $new, '/E', '/NFL', '/NDL', '/NJH', '/NJS', '/R:2', '/W:2')
& robocopy @rc2 | Out-Null
W ("robocopy 退出码 {0}（0-7 成功）" -f $LASTEXITCODE)
$cfgNew = Join-Path $new 'archiveagent.config.json'
$json = Get-Content -LiteralPath $cfgNew -Raw -Encoding UTF8 | ConvertFrom-Json
$json.Version = $NewVersion
$json.CenterBaseUrl = $CenterBaseUrl
$json | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $cfgNew -Encoding UTF8
$procNew = Start-Agent $new
$vNew = Wait-Version $AgentId $NewVersion
W ("中心观测：" + $vNew)
W ("新版心跳结果：" + $(if ($vNew -like "$NewVersion*") { '✔ 版本已变为 ' + $NewVersion } else { '✘ 未观测到新版本' }))
Stop-Process -Id $procNew.Id -Force -ErrorAction SilentlyContinue
Start-Sleep -Seconds 3

W "=== 3) 回退旧版：停止新版 → 用备份包恢复 → 重启 ==="
$rc3 = @($bak, $src, '/E', '/NFL', '/NDL', '/NJH', '/NJS', '/R:2', '/W:2')
& robocopy @rc3 | Out-Null
W ("robocopy 退出码 {0}（0-7 成功）" -f $LASTEXITCODE)
$oldVersion = (Get-Content -LiteralPath (Join-Path $src 'archiveagent.config.json') -Raw | ConvertFrom-Json).Version
W ("已回退包版本 = $oldVersion")
$procOld = Start-Agent $src
$vOld = Wait-Version $AgentId $oldVersion
W ("中心观测：" + $vOld)
W ("回退心跳结果：" + $(if ($vOld -like "$oldVersion*") { '✔ 旧版二进制在本中心仍可正常工作' } else { '✘ 回退后未观测到心跳' }))
Stop-Process -Id $procOld.Id -Force -ErrorAction SilentlyContinue
Start-Sleep -Seconds 2

W "=== 4) 清理 ==="
W "保留回退包：$bak"
W ("当前包目录版本 = " + (Get-Content -LiteralPath (Join-Path $src 'archiveagent.config.json') -Raw | ConvertFrom-Json).Version)
W "drill-agent-rollback-done"
