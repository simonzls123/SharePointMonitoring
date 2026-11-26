<#
.SYNOPSIS
在 SharePoint 服务器上释放 C 盘空间（现场：归档+多轮部署把 C: 写到 0，连 16KB 脚本都写不进去）。

.DESCRIPTION
只清"可再生成/可回退的冗余"，每一项都先算大小、再删，并在日志里留痕：
  1) `C:\SharePointMonitoring` 下**除最新 2 份以外**的部署备份（Api.bak-*/Api.bad-*/Worker.bak-*/Worker.bad-*/AgentDual.bak-*）；
  2) Windows 更新下载缓存 `C:\Windows\SoftwareDistribution\Download`（系统会按需重新下载）；
  3) IIS 日志 `C:\inetpub\logs\LogFiles`（仅日志）。
不碰：归档存储 `Archive\`、现场服务目录 `Api\`/`Worker\`/`AgentSom\`、配置与密钥。

.EXAMPLE
.\Free-FarmDiskSpace.ps1 -DryRun          # 只报告
.\Free-FarmDiskSpace.ps1                  # 执行
#>
[CmdletBinding()]
param(
    [switch]$DryRun,
    [int]$KeepBackups = 2,
    [switch]$IncludeWindowsUpdateCache,
    [switch]$IncludeIisLogs,
    [string]$Root = 'C:\SharePointMonitoring',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\free-disk.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}
function Size-Of([string]$p) {
    if (-not (Test-Path -LiteralPath $p)) { return 0 }
    return ((Get-ChildItem -LiteralPath $p -Recurse -File -Force -ErrorAction SilentlyContinue |
        Measure-Object -Property Length -Sum).Sum)
}
function Free-GB {
    $d = Get-CimInstance Win32_LogicalDisk -Filter "DeviceID='C:'"
    return [math]::Round($d.FreeSpace / 1GB, 2)
}
W ("开始：C: 剩余 {0} GB（DryRun={1}）" -f (Free-GB), $DryRun)

$patterns = @('Api.bak-*', 'Api.bad-*', 'Worker.bak-*', 'Worker.bad-*', 'AgentDual.bak-*')
$targets = @()
foreach ($p in $patterns) {
    $all = @(Get-ChildItem -LiteralPath $Root -Directory -Filter $p -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending)
    if ($all.Count -gt $KeepBackups) { $targets += $all | Select-Object -Skip $KeepBackups }
    W ("  {0}：共 {1} 份，保留最新 {2} 份 → 可删 {3} 份" -f $p, $all.Count, $KeepBackups, [Math]::Max(0, $all.Count - $KeepBackups))
}
if ($IncludeWindowsUpdateCache) { $targets += @(Get-Item 'C:\Windows\SoftwareDistribution\Download' -ErrorAction SilentlyContinue) }
if ($IncludeIisLogs) { $targets += @(Get-Item 'C:\inetpub\logs\LogFiles' -ErrorAction SilentlyContinue) }

$totalBytes = 0
foreach ($t in $targets) {
    $full = [System.IO.Path]::GetFullPath($t.FullName)
    $allowed = $full.StartsWith(([System.IO.Path]::GetFullPath($Root) + '\'), [StringComparison]::OrdinalIgnoreCase) -or
        $full.StartsWith('C:\Windows\SoftwareDistribution\Download', [StringComparison]::OrdinalIgnoreCase) -or
        $full.StartsWith('C:\inetpub\logs', [StringComparison]::OrdinalIgnoreCase)
    if (-not $allowed) { W ("  跳过（不在允许范围）：{0}" -f $full); continue }
    $sz = Size-Of $full
    $totalBytes += $sz
    if ($DryRun) { W ("  [DryRun] 将删除 {0}（{1:N2} GB）" -f $full, ($sz / 1GB)); continue }
    W ("  删除 {0}（{1:N2} GB）…" -f $full, ($sz / 1GB))
    try { Remove-Item -LiteralPath $full -Recurse -Force -ErrorAction Stop; W "    已删除" }
    catch { W ("    删除失败：" + $_.Exception.Message) }
}
W ("合计可释放 ≈ {0:N2} GB；结束后 C: 剩余 {1} GB" -f ($totalBytes / 1GB), (Free-GB))
W 'free-farm-disk-done'
