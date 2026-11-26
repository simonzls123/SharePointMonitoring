<#
.SYNOPSIS
只读诊断：在预览服务所在机器上，分别测量"中心 /open 直取"与"预览服务回源落盘"的速度，定位大文件慢在哪一段。

.DESCRIPTION
现场观察（2026-09-22）：63MB PDF 经**预览服务首次取流**要 22s（2.7MB/s），
而同一文件直接从中心 `/open` 取只要 1.3s（42–47MB/s），并发的后续读取是 102MB/s（本地缓存）。
本脚本在同一台机器上做两段对照：
  A) HttpClient 直接 GET 中心 /open（不落盘）→ 中心侧速度
  B) 同样的 GET 但边读边写本地文件（模拟预览服务 MaterializeAsync）→ 落盘影响
并把结果写到日志，便于判断是"网络/中心"还是"预览服务落盘/杀软"造成。
#>
[CmdletBinding()]
param(
    [string]$Url = 'http://192.0.2.3:5000/api/archive/open/ARC-20260921-7fa7c53e9a/large-doc.pdf',
    [string]$User = 'CONTOSO\svc-monitoring',
    [string]$OutputFile = 'C:\WebApps\DocPreview\temp\diag-upstream-speed.bin',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\diag-preview-upstream-speed.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    Write-Host $m
    try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { }
}
try { Set-Content -LiteralPath $LogPath -Value ("# preview upstream speed " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8 } catch { }
try { Add-Type -AssemblyName System.Net.Http -ErrorAction Stop } catch { }

$client = New-Object System.Net.Http.HttpClient
$client.Timeout = [TimeSpan]::FromMinutes(10)

function Measure-Pass([string]$title, [bool]$toDisk) {
    $req = New-Object System.Net.Http.HttpRequestMessage([System.Net.Http.HttpMethod]::Get, $Url)
    [void]$req.Headers.TryAddWithoutValidation('X-User', $User)
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $resp = $client.SendAsync($req, [System.Net.Http.HttpCompletionOption]::ResponseHeadersRead).GetAwaiter().GetResult()
    $stream = $resp.Content.ReadAsStreamAsync().GetAwaiter().GetResult()
    $buffer = New-Object byte[] (128 * 1024)
    $total = 0L
    $sink = $null
    if ($toDisk) { $sink = [System.IO.File]::Create($OutputFile) }
    try {
        while (($read = $stream.Read($buffer, 0, $buffer.Length)) -gt 0) {
            $total += $read
            if ($toDisk) { $sink.Write($buffer, 0, $read) }
        }
    } finally {
        if ($sink) { $sink.Dispose() }
        $stream.Dispose(); $resp.Dispose()
    }
    $sw.Stop()
    $mb = $total / 1MB
    $mbps = if ($sw.Elapsed.TotalSeconds -gt 0) { [math]::Round($mb / $sw.Elapsed.TotalSeconds, 1) } else { 0 }
    W ("  {0}：HTTP {1}  {2:N1} MB / {3:N2}s = {4} MB/s" -f $title, [int]$resp.StatusCode, $mb, $sw.Elapsed.TotalSeconds, $mbps)
}

W ("目标： " + $Url)
W "A) 只读不落盘（中心侧速度）"
Measure-Pass 'A 直取' $false
W "B) 边读边落盘（模拟预览服务回源）"
Measure-Pass 'B 落盘' $true
try { if (Test-Path -LiteralPath $OutputFile) { [System.IO.File]::Delete($OutputFile); W '  （已删除临时文件）' } } catch { }
W 'diag-preview-upstream-speed-done'
