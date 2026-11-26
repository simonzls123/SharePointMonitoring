<#
.SYNOPSIS
演练：归档进行到一半时把 Agent 进程强杀 —— 验证"不产生半成品归档、租约到期后自动重领并完成、源文件不丢"。

.DESCRIPTION
做法（在归档 Agent 所在服务器上执行）：
  1) 把 Agent 限速到 1 MB/s（MaxBytesPerSecond）+ 关掉近 N 天修改保护（RecentModifyGuardDays=0），重启服务；
  2) 等它开始跑一个 Archive 任务（从日志"领取任务 #N Archive ARC-xxx"识别 archiveId）；
  3) 复制进行中 **Stop-Process -Force** 强杀进程；
  4) 立刻取证：共享存储上该 archiveId 只剩 .staging（半成品），没有 .bin/.json；
  5) 重启服务（等价于服务自动重启），等租约到期（LeaseSeconds）后任务被重新领取；
  6) 取证：任务最终 Completed、.bin 大小 = 源文件大小、占位已建、staging 已清理；
  7) 还原配置（限速 0 / 保护 7）。

只改本机 archiveagent.config.json；不删任何真实文档（源文件在归档成功前不会被删）。

.EXAMPLE
.\Run-OnSharePoint.ps1 -ScriptPath .\tools\Drill-AgentCrashMidArchive.ps1 -RemoteHost WIN-BTK47LMFDFJ `
  -LogFile C:\SharePointMonitoring\tools\drill-crash-midarchive.log -LogDoneMarker drill-crash-done
#>
[CmdletBinding()]
param(
    [string]$ConfigPath = 'C:\SharePointMonitoring\ArchiveAgent\archiveagent.config.json',
    [string]$ServiceName = 'SharePointArchiveAgent',
    [string]$AgentLog = 'C:\SharePointMonitoring\ArchiveAgent\logs\archive-agent.log',
    [string]$StorageRoot = '\\WIN-0HCOS5TO4J1\ArchiveStore',
    [string]$SiteUrl = 'http://192.0.2.1/sites/CodexArchive',
    [int]$WaitStartSeconds = 150,
    [int]$KillDelayAfterClaimSeconds = 3,
    [int]$WaitCompleteSeconds = 420,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\drill-crash-midarchive.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# 归档中途强杀演练 " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8

function AgentConfig { Get-Content -LiteralPath $ConfigPath -Raw -Encoding UTF8 | ConvertFrom-Json }
function SetAgentConfig([hashtable]$props) {
    $j = AgentConfig
    foreach ($k in $props.Keys) {
        if ($j.PSObject.Properties.Name -contains $k) { $j.$k = $props[$k] } else { $j | Add-Member -NotePropertyName $k -NotePropertyValue $props[$k] }
    }
    $j | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $ConfigPath -Encoding UTF8
}
function Restart-Agent { Restart-Service -Name $ServiceName -Force -ErrorAction SilentlyContinue; Start-Sleep -Seconds 15 }
function Sql([string]$q) {
    Add-Type -AssemblyName System.Data
    $cs = 'Server=192.0.2.6;Database=SharePointMonitoring;Integrated Security=True;TrustServerCertificate=True;Encrypt=False;Connect Timeout=8'
    $cn = New-Object System.Data.SqlClient.SqlConnection $cs
    $cn.Open()
    $cmd = $cn.CreateCommand(); $cmd.CommandText = $q; $cmd.CommandTimeout = 60
    $rd = $cmd.ExecuteReader()
    $rows = @()
    while ($rd.Read()) {
        $row = [ordered]@{}
        for ($i = 0; $i -lt $rd.FieldCount; $i++) { $row[$rd.GetName($i)] = $rd.GetValue($i) }
        $rows += [pscustomobject]$row
    }
    $rd.Close(); $cn.Close()
    return $rows
}
function StorageProbe([string]$archiveId) {
    if ([string]::IsNullOrWhiteSpace($archiveId)) { W "  （还没有 archiveId，跳过存储探查）"; return }
    $bucket = $archiveId
    try {
        # 与 LocalArchiveStorage 一致：分片目录 = sha256(archiveId) 前 8 位十六进制，分两级
        $sha = [System.Security.Cryptography.SHA256]::Create()
        $hash = $sha.ComputeHash([System.Text.Encoding]::UTF8.GetBytes($archiveId))
        $hex = (($hash[0..3] | ForEach-Object { $_.ToString('x2') }) -join '')
    } catch { $hex = '' }
    if (-not $hex) { return }
    $dir = Join-Path $StorageRoot (Join-Path $hex.Substring(0, 2) $hex.Substring(2, 2))
    W ("  存储目录: {0}" -f $dir)
    foreach ($ext in @('.bin', '.json', '.staging', '.ref')) {
        $f = Join-Path $dir ($archiveId + $ext)
        if (Test-Path -LiteralPath $f) { W ("    {0} 存在，{1} 字节" -f $ext, (Get-Item -LiteralPath $f).Length) }
        else { W ("    {0} 不存在" -f $ext) }
    }
}

if (-not (Test-Path -LiteralPath $ConfigPath)) { throw "找不到配置 $ConfigPath" }
$backup = "$ConfigPath.crash-bak"
Copy-Item -LiteralPath $ConfigPath -Destination $backup -Force

$archiveId = $null
# 日志基线必须在**任何重启之前**取：演练第 1 步会重启服务，而 agent 可能在重启后
# 几秒内就领走任务（现场：08:26:17 开始演练，08:26:25 已经领取，基线若放在第 2 步就整段漏掉 → 白等超时）。
$logBase = if (Test-Path -LiteralPath $AgentLog) { @(Get-Content -LiteralPath $AgentLog -Encoding UTF8).Count } else { 0 }
try {
    W "== 1. 注入：限速 1MB/s + 关闭近 N 天保护 =="
    SetAgentConfig @{ MaxBytesPerSecond = 1048576 }
    $j = AgentConfig
    $j.FastScan.RecentModifyGuardDays = 0
    $j | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $ConfigPath -Encoding UTF8
    Restart-Agent
    W ("  服务状态 {0}；限速 1 MB/s，保护 0 天" -f (Get-Service -Name $ServiceName -ErrorAction SilentlyContinue).Status)

    W ""
    W ("== 2. 等它开始跑 Archive 任务（最多 {0}s）==" -f $WaitStartSeconds)
    $deadline = (Get-Date).AddSeconds($WaitStartSeconds)
    while ((Get-Date) -lt $deadline) {
        $lines = @(Get-Content -LiteralPath $AgentLog -Encoding UTF8 -ErrorAction SilentlyContinue)
        if ($lines.Count -lt $logBase) { $logBase = 0 }   # 日志被重写/轮转
        $newLines = @($lines | Select-Object -Skip $logBase | Where-Object { $_ -match '领取任务 #(\d+)' })
        if ($newLines.Count -gt 0) {
            # 日志格式换过几版：只从日志里取 job id，archiveId 一律回库里查（不依赖类型/文件名的书写顺序）
            $jobId = [regex]::Match(($newLines | Select-Object -Last 1), '领取任务 #(\d+)').Groups[1].Value
            $jobRow = Sql ("SELECT TOP 1 id, job_type, archive_id, status FROM archive_job WHERE id = $jobId")
            if ($jobRow -and $jobRow[0].job_type -eq 'Archive') {
                $st = $jobRow[0].status
                if ($st -in @('ArchivePending', 'Claimed', 'Running', 'Archiving')) {
                    $archiveId = $jobRow[0].archive_id
                    W ("  已开始: job #{0} [{1}] archiveId={2} 状态={3}" -f $jobRow[0].id, $jobRow[0].job_type, $archiveId, $st)
                    break
                }
                # 已经跑完了 = 错过了窗口（例如限速没生效/文件太小）。明确报出来，别假装杀了进程。
                W ("  ! 任务 #{0} 已经是终态 {1}（错过窗口，本次无法做中途强杀）" -f $jobRow[0].id, $st)
                $logBase = $lines.Count    # 跳过这一条，继续等下一个新领取
            }
            else { W ("  （忽略非归档任务 job #{0}）" -f $jobId); $logBase = $lines.Count }
        }
        Start-Sleep -Seconds 5
    }
    if (-not $archiveId) { W "  !!! 等待超时：没有新的 Archive 任务开跑（检查策略目录是否有新文件/保护是否关闭）" }
    else {
        Start-Sleep -Seconds $KillDelayAfterClaimSeconds
        W ""
        W "== 3. 强杀 Agent 进程（模拟崩溃）=="
        $ps = Get-Process -Name 'Archive.Agent' -ErrorAction SilentlyContinue
        if ($ps) { $ps | Stop-Process -Force; W ("  已强杀 PID " + ($ps.Id -join ',')) } else { W "  没有找到 Archive.Agent 进程" }
        Start-Sleep -Seconds 2
        W ("  进程还在吗: {0}" -f ([bool](Get-Process -Name 'Archive.Agent' -ErrorAction SilentlyContinue)))
        $row = Sql ("SELECT id, status, retry_count, lease_until, claim_version FROM archive_job WHERE archive_id='$archiveId' ORDER BY id DESC")
        W ("  任务状态: " + (($row | ForEach-Object { "#$($_.id) $($_.status) retry=$($_.retry_count) lease=$($_.lease_until) ver=$($_.claim_version)" }) -join ' ; '))
        W "  崩溃瞬间的存储内容（应只有 .staging，没有 .bin/.json）:"
        StorageProbe $archiveId
    }
} finally {
    W ""
    W "== 4. 重启服务，等租约到期后自动重领 =="
    Restart-Agent
    W ("  服务状态 {0}" -f (Get-Service -Name $ServiceName -ErrorAction SilentlyContinue).Status)
}

if ($archiveId) {
    $deadline = (Get-Date).AddSeconds($WaitCompleteSeconds)
    $done = $false
    while ((Get-Date) -lt $deadline) {
        $row = Sql ("SELECT TOP 1 status, retry_count, claim_version FROM archive_job WHERE archive_id='$archiveId' ORDER BY id DESC")
        $st = $row[0].status
        if ($st -in @('Archived', 'Completed', 'Failed', 'ArchiveFailed')) { $done = $true; W ("  任务终态: {0}（retry={1} claim_version={2}）" -f $st, $row[0].retry_count, $row[0].claim_version); break }
        Start-Sleep -Seconds 10
    }
    if (-not $done) { W ("  仍未终态（超过 {0}s）：" -f $WaitCompleteSeconds) }
    $item = Sql ("SELECT TOP 1 status, file_length, sha256 FROM archive_item WHERE archive_id='$archiveId'")
    W ("  归档项: " + (($item | ForEach-Object { "$($_.status) len=$($_.file_length) sha=$($_.sha256)" }) -join ' ; '))
    W "  最终存储内容:"
    StorageProbe $archiveId
    $logLines = Get-Content -LiteralPath $AgentLog -Tail 60 -Encoding UTF8 -ErrorAction SilentlyContinue | Where-Object { $_ -match [regex]::Escape($archiveId) -or $_ -match '领取任务' } | Select-Object -Last 8
    W "  相关日志:"
    $logLines | ForEach-Object { W ("    " + $_) }
}

W ""
W "== 5. 还原配置（限速 0 / 保护 7）=="
if (Test-Path -LiteralPath $backup) {
    Copy-Item -LiteralPath $backup -Destination $ConfigPath -Force
    Restart-Agent
    $j = AgentConfig
    W ("  已还原：MaxBytesPerSecond={0} GuardDays={1} 服务={2}" -f $j.MaxBytesPerSecond, $j.FastScan.RecentModifyGuardDays, (Get-Service -Name $ServiceName -ErrorAction SilentlyContinue).Status)
} else { W "  !!! 备份丢失，需人工检查配置" }
W "drill-crash-done"
