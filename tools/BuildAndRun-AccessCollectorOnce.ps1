<#
.SYNOPSIS
在 SharePoint 服务器上构建"独立访问采集组件"（Access.Collector）并跑一轮，验证 IIS 访问热度能入库。

.DESCRIPTION
背景（2026-09-22）：`doc_access_summary` 只有 13 行、`access_collector_state` 最后成功是 09-18/09-19 ——
专门负责"谁在什么时候访问了哪个文档"的 Access.Collector **没有在跑**。
而"近 N 天访问过 / 从未访问"这类归档条件正是靠它（走 IIS 日志，不依赖 SP 审计开关）。

本脚本：publish（net472，带 SOM 便于将来启用审计源）→ 生成配置（用现场真实 W3SVC 日志目录）
→ `--console --once` 跑一轮 → 回读中心 access_collector_state / doc_access_summary。

注意：Token 必须是中心认可的有效 Agent Token（不是 demo-agent-token）。
#>
[CmdletBinding()]
param(
    [string]$Project = 'C:\SharePointMonitoring\_src\src\Access.Collector\Access.Collector.csproj',
    [string]$InstallDir = 'C:\SharePointMonitoring\AccessCollector',
    [string]$CenterBaseUrl = 'http://127.0.0.1:5000',
    [Parameter(Mandatory = $true)][string]$Token,
    # 注意：**不要**把根站点 URL 放进来（或放在最前）。匹配器按"第一个前缀命中"归属，
    # 根 URL "/" 会吞掉所有路径 —— 实测第一轮 39 篇文档全算到根站点、ArchTest01/02 各 0 篇。
    [string[]]$SiteUrls = @('http://win-0hcos5to4j1/sites/ArchTest01', 'http://win-0hcos5to4j1/sites/ArchTest02'),
    [int]$IntervalSeconds = 900,
    [switch]$SkipBuild,
    # 重扫历史日志（删除游标与累计状态）：改了 SiteUrls 之后要让历史行按新归属重新汇总时用。
    # 中心按 doc_url_norm 幂等 upsert 且计数取 max，所以重扫不会把计数翻倍。
    [switch]$ResetCursor,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\access-collector-run.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value ("[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m) -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# 访问采集组件 " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8

# 传参兜底：`-SiteUrls a,b` 在 PowerShell 里会绑定成一个含逗号的字符串（同归档 Agent 的站点列表坑）。
# 这里统一拆开，避免写进配置后变成"一个不存在的站点"导致采不到任何数据。
$SiteUrls = @(
    foreach ($u in $SiteUrls) { foreach ($p in ([string]$u -split '[,;]')) { $v = $p.Trim(); if ($v) { $v.TrimEnd('/') } } }
) | Select-Object -Unique
if ($SiteUrls.Count -eq 0) { W '!!! SiteUrls 为空'; exit 1 }

if (-not $SkipBuild) {
    W ("publish -> " + $InstallDir)
    New-Item -ItemType Directory -Path $InstallDir -Force | Out-Null
    & dotnet publish $Project -c Release -o $InstallDir -p:EnableSharePointSom=true --nologo -v m 2>&1 | ForEach-Object { W ("  " + $_) }
    W ("退出码 " + $LASTEXITCODE)
}
$exe = Join-Path $InstallDir 'Access.Collector.exe'
if (-not (Test-Path -LiteralPath $exe)) { W ("!!! 缺少 " + $exe); exit 1 }

W ""
W "== 现场 IIS 日志目录 =="
$iisDirs = @(Get-ChildItem -LiteralPath 'C:\inetpub\logs\LogFiles' -Directory -ErrorAction SilentlyContinue | Select-Object -ExpandProperty FullName)
foreach ($d in $iisDirs) { W ("  " + $d + "（" + @(Get-ChildItem -LiteralPath $d -Filter 'u_ex*.log' -File -ErrorAction SilentlyContinue).Count + " 个 u_ex 日志）") }
if ($iisDirs.Count -eq 0) { W "  !!! 没有找到 IIS 日志目录"; exit 1 }

$cfg = Join-Path $InstallDir 'accesscollector.config.json'
$cfgObj = [ordered]@{
    CollectorId        = ('ACCESS-' + $env:COMPUTERNAME)
    CenterBaseUrl      = $CenterBaseUrl
    Token              = $Token
    SiteUrls           = $SiteUrls
    IisLogDirectories  = $iisDirs
    IisLogPattern      = 'u_ex*.log'
    IntervalSeconds    = $IntervalSeconds
    MaxLinesPerRun     = 0
    PushBatchSize      = 500
    EnableIisSource    = $true
    EnableAuditSource  = $false
    IisCursorFile      = 'C:\ProgramData\AccessCollector\iis-cursors.json'
    StateFile          = 'C:\ProgramData\AccessCollector\access-state.json'
}
New-Item -ItemType Directory -Path 'C:\ProgramData\AccessCollector' -Force | Out-Null
$cfgObj | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $cfg -Encoding UTF8
W ""
W ("已写配置 " + $cfg)
if ($ResetCursor) {
    foreach ($f in @($cfgObj.IisCursorFile, $cfgObj.StateFile)) {
        if (Test-Path -LiteralPath $f) { Remove-Item -LiteralPath $f -Force; W ("已删除状态文件 " + $f) }
    }
}

W ""
W "== 跑一轮（--console --once）=="
$out = Join-Path $env:TEMP ("access-" + [guid]::NewGuid().ToString('N') + ".out")
$err = Join-Path $env:TEMP ("access-" + [guid]::NewGuid().ToString('N') + ".err")
$p = Start-Process -FilePath $exe -ArgumentList @('--console', '--once') -WorkingDirectory $InstallDir -RedirectStandardOutput $out -RedirectStandardError $err -PassThru -WindowStyle Hidden -Wait
W ("退出码 " + $p.ExitCode)
if (Test-Path -LiteralPath $out) { Get-Content -LiteralPath $out -ErrorAction SilentlyContinue | Select-Object -Last 25 | ForEach-Object { W ("  out: " + $_) } }
if (Test-Path -LiteralPath $err) { Get-Content -LiteralPath $err -ErrorAction SilentlyContinue | Select-Object -Last 15 | ForEach-Object { W ("  err: " + $_) } }
W "access-collector-once-done"
