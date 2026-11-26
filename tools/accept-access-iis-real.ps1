<#
.SYNOPSIS
访问采集（IIS 源）真实数据验收（PRD v3 R3）。

.DESCRIPTION
用 Archive.Core 里"出厂"的 IIS 解析器与访问聚合器，对真实 IIS 日志跑完整链路：
  #Fields 头解析 → 逐行解析 → 噪声过滤（匿名/自动化/失败请求）→ 文档级访问汇总。
重复 Rounds 轮并断言每轮结果一致；输出汇总统计与 Top 文档。

.NOTES
- 只读；日志可来自本机目录或 SMB 共享目录。
- 用法：& .\tools\accept-access-iis-real.ps1 -LogDir '\\192.0.2.3\c$\inetpub\logs\LogFiles\W3SVC783413105' -SiteUrl 'http://win-0hcos5to4j1/sites/ArchTest01' -Rounds 3
#>
[CmdletBinding()]
param(
    [string]$LogDir = $(if ($env:ARCHIVE_IIS_LOG_DIR) { $env:ARCHIVE_IIS_LOG_DIR } else { 'runtime\iis-real' }),
    [string]$SiteUrl = 'http://win-0hcos5to4j1/sites/ArchTest01',
    [int]$Rounds = 3,
    [int]$Top = 5
)

$ErrorActionPreference = 'Stop'
$coreDll = Join-Path $PSScriptRoot '..\src\Archive.Core\bin\Debug\netstandard2.0\Archive.Core.dll'
if (-not (Test-Path $coreDll)) { throw "未找到 Archive.Core.dll（先构建）：$coreDll" }
Add-Type -Path $coreDll

$files = @(Get-ChildItem -LiteralPath $LogDir -Filter '*.log' -File -ErrorAction Stop | Sort-Object Name)
if ($files.Count -eq 0) { throw "目录内没有 .log：$LogDir" }
$totalMb = [math]::Round((($files | Measure-Object Length -Sum).Sum / 1MB), 1)
Write-Host ("日志文件 {0} 个，共 {1} MB；站点={2}" -f $files.Count, $totalMb, $SiteUrl)

$signatures = @()
foreach ($round in 1..$Rounds) {
    $fields = $null
    $agg = New-Object Archive.Core.Access.DocAccessAggregator((Get-Date).ToUniversalTime(), $SiteUrl, 'IIS')
    $lines = 0; $parsed = 0; $bad = 0
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    foreach ($f in $files) {
        foreach ($line in [System.IO.File]::ReadLines($f.FullName)) {
            $lines++
            if ($null -eq $fields) {
                $tmp = $null
                if ([Archive.Core.Access.IisAccessLogParser]::TryParseHeader($line, [ref]$tmp)) { $fields = $tmp; continue }
            }
            if ($null -eq $fields) { continue }
            $ev = $null
            if ([Archive.Core.Access.IisAccessLogParser]::TryParseLine($line, $fields, [ref]$ev)) { $agg.Add($ev); $parsed++ }
            else { $bad++ }
        }
    }
    $sw.Stop()
    $docs = @($agg.Build())
    $withAccess = @($docs | Where-Object { $_.LastAccessUtc -ne $null })
    $sig = "{0}|{1}|{2}|{3}|{4}" -f $lines, $parsed, $docs.Count, $withAccess.Count, $agg.Accepted
    $signatures += $sig
    Write-Host ("第 {0} 轮：行={1} 解析={2} 未解析={3} → 文档={4}（有访问记录 {5}）接受事件={6} 噪声={7} 非文档={8}；耗时 {9} ms" -f `
        $round, $lines, $parsed, $bad, $docs.Count, $withAccess.Count, $agg.Accepted, $agg.SkippedNoise, $agg.SkippedNotDocument, $sw.ElapsedMilliseconds)
    if ($round -eq 1) {
        Write-Host ("  Top{0} 文档（按 365 天窗口次数）：" -f $Top)
        $docs | Sort-Object AccessCount365d -Descending | Select-Object -First $Top | ForEach-Object {
            Write-Host ("    {0}  365d={1}  最近访问={2:yyyy-MM-dd HH:mm}" -f $_.DocUrlNorm, $_.AccessCount365d, $_.LastAccessUtc)
        }
    }
}

$distinct = @($signatures | Select-Object -Unique)
if ($distinct.Count -ne 1) { Write-Host ("不稳定：{0}" -f ($signatures -join ' , ')) -ForegroundColor Red; exit 1 }
Write-Host ("验收通过：{0} 轮一致（{1}）" -f $Rounds, $distinct[0]) -ForegroundColor Green
