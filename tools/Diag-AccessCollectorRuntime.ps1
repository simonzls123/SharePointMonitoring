<#
.SYNOPSIS
只读诊断：访问采集器（Access.Collector）的计划任务、最近运行结果、游标文件、日志尾巴。

.DESCRIPTION
背景：doc_access_summary / access_collector_state 的 watermark 停在数小时前，
需要回答"采集器到底还在不在跑、跑到了哪里、上次结果是什么"。
本脚本不修改任何状态。
#>
[CmdletBinding()]
param(
    [string]$TaskName = 'AccessCollector',
    [string]$InstallDir = 'C:\SharePointMonitoring\AccessCollector',
    [string]$StateDir = 'C:\ProgramData\AccessCollector',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\diag-access-collector-runtime.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    Write-Host $m
    try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { }
}
try { Set-Content -LiteralPath $LogPath -Value ("# access collector runtime diag " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8 } catch { }

W ("主机={0} 现在={1}" -f $env:COMPUTERNAME, (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'))

W ''
W '== 计划任务 =='
$q = & schtasks.exe /query /tn $TaskName /fo LIST /v 2>&1
if ($LASTEXITCODE -ne 0) { W ("  任务不存在或查询失败: " + ($q -join ' ')) }
else { $q | Where-Object { $_ -match '\S' } | ForEach-Object { W ('  ' + $_.Trim()) } }

W ''
W '== 安装目录 =='
if (Test-Path -LiteralPath $InstallDir) {
    Get-ChildItem -LiteralPath $InstallDir -File | Sort-Object LastWriteTime -Descending | Select-Object -First 12 |
        ForEach-Object { W ('  {0,-32} {1,10} {2}' -f $_.Name, $_.Length, $_.LastWriteTime) }
} else { W ('  缺少 ' + $InstallDir) }

W ''
W '== 状态/游标目录 =='
if (Test-Path -LiteralPath $StateDir) {
    Get-ChildItem -LiteralPath $StateDir -Recurse -File | Sort-Object LastWriteTime -Descending | Select-Object -First 12 |
        ForEach-Object { W ('  {0,-32} {1,10} {2}' -f $_.Name, $_.Length, $_.LastWriteTime) }
    $cursor = Join-Path $StateDir 'iis-cursors.json'
    if (Test-Path -LiteralPath $cursor) {
        W '  -- iis-cursors.json --'
        $raw = Get-Content -LiteralPath $cursor -Raw
        if ($raw.Length -gt 4000) { $raw = $raw.Substring(0, 4000) + '...(截断)' }
        W ('  ' + $raw)
    }
} else { W ('  缺少 ' + $StateDir) }

W ''
W '== 日志尾巴 =='
$logFiles = @()
if (Test-Path -LiteralPath $StateDir) { $logFiles += Get-ChildItem -LiteralPath $StateDir -Recurse -File -Filter '*.log' -ErrorAction SilentlyContinue }
if (Test-Path -LiteralPath $InstallDir) { $logFiles += Get-ChildItem -LiteralPath $InstallDir -File -Filter '*.log' -ErrorAction SilentlyContinue }
if ($logFiles.Count -eq 0) { W '  没有 .log 文件' }
foreach ($lf in $logFiles) {
    W ('  -- {0} ({1}, 最后写入 {2}) --' -f $lf.FullName, $lf.Length, $lf.LastWriteTime)
    Get-Content -LiteralPath $lf.FullName -Tail 25 -Encoding UTF8 | ForEach-Object { W ('    ' + $_) }
}

W ''
W '== 任务最近运行信息（TaskScheduler 事件） =='
try {
    Get-WinEvent -FilterHashtable @{ LogName = 'Microsoft-Windows-TaskScheduler/Operational'; StartTime = (Get-Date).AddHours(-12) } -MaxEvents 40 -ErrorAction Stop |
        Where-Object { $_.Message -match 'AccessCollector' } |
        Select-Object -First 20 | ForEach-Object { W ('  {0} [{1}] {2}' -f $_.TimeCreated, $_.Id, (($_.Message -split "`r?`n")[0])) }
} catch { W ('  读取任务计划事件失败: ' + $_.Exception.Message) }

W ''
W '== IIS 日志目录（最近写入） =='
try {
    $iisLogDirs = Get-ChildItem 'C:\inetpub\logs\LogFiles' -Directory -ErrorAction SilentlyContinue
    foreach ($d in $iisLogDirs) {
        $f = Get-ChildItem -LiteralPath $d.FullName -File -Filter '*.log' -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending | Select-Object -First 1
        if ($f) { W ('  {0,-28} {1,10} {2}' -f $d.Name, $f.Length, $f.LastWriteTime) }
    }
} catch { W ('  读取 IIS 日志失败: ' + $_.Exception.Message) }

W 'diag-access-collector-runtime-done'
