<#
.SYNOPSIS
PRD v3 A15 降级链验证（真机）：按需水合（recall）——用 SOM 版 Agent 把归档文档还原回 SharePoint 原位置。

.DESCRIPTION
在 SharePoint 服务器本地执行：
  1) 启动 SOM 版 Agent（Archive.Agent.exe --console --config <dir>\archiveagent.config.json），等中心出现心跳；
  2) 调中心 `POST /api/archive/online-open/recall`（冲突模式 Overwrite）创建还原任务；
  3) 轮询 archive_item 状态直到 Restored；
  4) 用 SOM 读回原文件，校验长度与 SHA256 是否等于归档内容（= 水合成功，占位已被真实文件替代）；
  5) 停止 Agent。
这是"OOS 不可用"时 PRD 指定的降级路径之一（另一条是只读下载，已单独验证）。
#>
[CmdletBinding()]
param(
    [string]$AgentDir = 'C:\SharePointMonitoring\AgentSom',
    [string]$AgentId = 'WIN-APP02-SOM',
    [string]$ArchiveId = 'ARC-20260919-ONLINEOK01',
    [string]$FileUrl = '/sites/ArchTest01/Shared Documents/arch-big-ArchTest01.bin',
    [long]$ExpectedLength = 1044,
    [string]$ExpectedSha256 = '353984cfcd2c5579a21667872e3f0a9c3d78c635024e44c49cd3ddfbd5587775',
    [string]$ConflictMode = 'Overwrite',
    [string]$CenterBaseUrl = 'http://127.0.0.1:5000',
    [int]$WaitSeconds = 180,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\drill-recall.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}
function CenterPost([string]$path, [string]$json) {
    $h = @{ 'X-User' = 'CONTOSO\svc-monitoring'; 'X-Role' = 'SystemAdmin' }
    return Invoke-RestMethod -Uri "$CenterBaseUrl$path" -Method Post -Headers $h -Body $json -ContentType 'application/json' -TimeoutSec 60
}
function CenterGet([string]$path) {
    $h = @{ 'X-User' = 'CONTOSO\svc-monitoring'; 'X-Role' = 'SystemAdmin' }
    return Invoke-RestMethod -Uri "$CenterBaseUrl$path" -Headers $h -TimeoutSec 60
}
function Get-FileState {
    try {
        Add-PSSnapin Microsoft.SharePoint.PowerShell -ErrorAction SilentlyContinue
        $site = New-Object Microsoft.SharePoint.SPSite('http://win-0hcos5to4j1/sites/ArchTest01')
        try {
            $web = $site.OpenWeb()
            try {
                $f = $web.GetFile($FileUrl)
                if (-not $f.Exists) { return $null }
                $bytes = $f.OpenBinary()
                $sha = (Get-FileHash -InputStream (New-Object IO.MemoryStream(, $bytes)) -Algorithm SHA256).Hash
                return [pscustomobject]@{ Length = $f.Length; Sha256 = $sha }
            } finally { $web.Dispose() }
        } finally { $site.Dispose() }
    } catch { W ("SOM 读取失败：" + $_.Exception.Message); return $null }
}

$ok = [ordered]@{}
W "=== 0) 水合前 SP 实况 ==="
$before = Get-FileState
if ($before) { W ("  {0} 字节 SHA256={1}（应为占位，含魔术头 SPS-ARCHIVED-V1）" -f $before.Length, $before.Sha256) }

W "=== 1) 启动 SOM 版 Agent ==="
$exe = Join-Path $AgentDir 'Archive.Agent.exe'
$cfg = Join-Path $AgentDir 'archiveagent.config.json'
$out = Join-Path $AgentDir 'drill-recall.out.log'
$proc = Start-Process -FilePath $exe -ArgumentList @('--console', '--config', $cfg) -WorkingDirectory $AgentDir -PassThru -WindowStyle Hidden -RedirectStandardOutput $out
W ("  PID={0}（配置 AgentId={1}，中心={2}）" -f $proc.Id, (Get-Content $cfg -Raw | ConvertFrom-Json).AgentId, (Get-Content $cfg -Raw | ConvertFrom-Json).CenterBaseUrl)
$deadline = (Get-Date).AddSeconds($WaitSeconds)
$seen = $false
while ((Get-Date) -lt $deadline) {
    Start-Sleep -Seconds 5
    try {
        $agents = (CenterGet '/api/archive/agents/monitor').agents
        $me = @($agents | Where-Object { $_.agentId -eq $AgentId })
        if ($me.Count -gt 0 -and $me[0].lastHeartbeat) { $seen = $true; W ("  中心已看到 Agent：{0}，心跳 {1}" -f $me[0].agentId, $me[0].lastHeartbeat); break }
    } catch { }
}
$ok['agentHeartbeat'] = $seen

W "=== 2) 触发按需水合（recall，冲突模式 $ConflictMode）==="
try {
    $resp = CenterPost '/api/archive/online-open/recall' ("{""archiveId"":""$ArchiveId"",""conflictMode"":""$ConflictMode""}")
    W ("  响应：" + ($resp | ConvertTo-Json -Compress))
    $ok['recallAccepted'] = [bool]$resp.recalled
} catch { W ("  recall 调用失败：" + $_.Exception.Message); $ok['recallAccepted'] = $false }

W "=== 3) 等待还原完成（轮询 archive_item 状态）==="
$deadline = (Get-Date).AddSeconds($WaitSeconds)
$status = ''
while ((Get-Date) -lt $deadline) {
    Start-Sleep -Seconds 5
    try { $item = CenterGet "/api/archive/items/$ArchiveId"; $status = $item.status } catch { }
    W ("  状态 = $status")
    if ($status -eq 'Restored') { break }
    if ($status -eq 'RestoreFailed') { break }
}
$ok['restored'] = ($status -eq 'Restored')

W "=== 4) 水合后 SP 实况（应等于归档内容）==="
$after = Get-FileState
if ($after) {
    W ("  {0} 字节 SHA256={1}" -f $after.Length, $after.Sha256)
    $ok['contentHydrated'] = ($after.Length -eq $ExpectedLength -and $after.Sha256 -ieq $ExpectedSha256)
} else { W '  文件不存在！'; $ok['contentHydrated'] = $false }

W "=== 5) 停止 Agent ==="
Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue
Start-Sleep -Seconds 2
W ("Agent 进程状态：{0}" -f $(if (Get-Process -Id $proc.Id -ErrorAction SilentlyContinue) { '仍在运行' } else { '已停止' }))

W ("汇总：" + (($ok.Keys | ForEach-Object { "$_=$($ok[$_])" }) -join ' '))
$failed = @($ok.Keys | Where-Object { -not $ok[$_] })
W ("结果：" + $(if ($failed.Count -eq 0) { 'A15 按需水合全部符合预期' } else { '失败项 ' + ($failed -join ', ') }))
W "drill-recall-done"
