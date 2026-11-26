<#
.SYNOPSIS
演练：预览服务（IIS 站点 DocPreview/8080）挂掉时，用户点归档占位会看到什么（可用性行为取证）。

.DESCRIPTION
步骤：
  1) 停掉/回收 DocPreview 站点（Stop-Website / Stop-WebAppPool）；
  2) 以"浏览器"身份请求归档占位（Accept: text/html, 不自动跟随跳转），记录状态码/Location；
  3) 跟随跳转，抓最终页面的状态码/长度/标题/是否含错误提示或下载链接；
  4) **无论成败都恢复站点**（Start-Website + 回收池）；
  5) 恢复后复验预览链路正常。

注意：本演练只动 IIS 站点状态，不改配置；finally 保证恢复。

.EXAMPLE
.\Run-OnSharePoint.ps1 -ScriptPath .\tools\Drill-PreviewServiceDown.ps1 -LogFile C:\SharePointMonitoring\tools\drill-preview-down.log -LogDoneMarker drill-preview-down-done
#>
[CmdletBinding()]
param(
    [string]$SiteName = 'DocPreview',
    [string]$AppPool = 'DocPreviewPool',
    [int]$Port = 8080,
    # 用农场自己的 AAM 主机名（在农场机上按 IP 访问可能被本机代理/DNS 拦掉，第一版就踩了这个：
    # 探针全部返回 status=0，看起来"宕机时完全没有响应"，其实是探针自己没发出去）。
    [string]$SampleUrl = 'http://win-0hcos5to4j1/sites/ArchTest01/Shared Documents/dp-demo/codex-styled.xlsx',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\drill-preview-down.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# 预览服务宕机演练 " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8
Import-Module WebAdministration -ErrorAction SilentlyContinue
# Windows PowerShell 5.1 默认不加载 System.Net.Http（HttpClient/HttpRequestMessage 都在里面），
# 不加这句会报"找不到类型 System.Net.Http.HttpRequestMessage"（本地 pwsh 7 不会有这个问题）。
try { Add-Type -AssemblyName System.Net.Http -ErrorAction SilentlyContinue } catch { W ("Add-Type System.Net.Http 失败: " + $_.Exception.Message) }

function Probe([string]$tag) {
    $h = New-Object System.Net.Http.HttpClientHandler
    $h.Credentials = New-Object System.Net.NetworkCredential('administrator', 'REPLACE_WITH_SECRET', 'INSIGHT')
    $h.PreAuthenticate = $true
    $h.AllowAutoRedirect = $false
    $h.UseProxy = $false
    $cl = [System.Net.Http.HttpClient]::new($h)
    $cl.Timeout = [TimeSpan]::FromSeconds(40)
    $r = $null
    try {
        $g = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::Get, $SampleUrl)
        $g.Headers.Add('Accept', 'text/html,application/xhtml+xml')
        $r = $cl.SendAsync($g).GetAwaiter().GetResult()
    } catch {
        W ("  [{0}] 请求本身失败: {1}" -f $tag, $_.Exception.GetBaseException().Message)
        return
    }
    W ("  [{0}] 占位 GET -> {1} {2}" -f $tag, [int]$r.StatusCode, $r.ReasonPhrase)
    W ("  [{0}] Location = {1}" -f $tag, $r.Headers.Location)
    W ("  [{0}] X-Archive-OnlinePreview = {1}" -f $tag, ($(if ($r.Headers.Contains('X-Archive-OnlinePreview')) { ($r.Headers.GetValues('X-Archive-OnlinePreview') -join ',') } else { '(无)' })))
    # 直接返回字节（降级生效）时也要把关键头打出来：否则只看到 200，看不出拿到的到底是不是真文档
    $len = $r.Content.Headers.ContentLength
    $ctype = $r.Content.Headers.ContentType
    $ro = if ($r.Headers.Contains('X-Archive-ReadOnly')) { ($r.Headers.GetValues('X-Archive-ReadOnly') -join ',') } else { '(无)' }
    $bytes = $r.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult().Length
    W ("  [{0}] Content-Length={1} Content-Type={2} X-Archive-ReadOnly={3} 实际字节={4}" -f $tag, $len, $ctype, $ro, $bytes)
    if ($r.Headers.Location) {
        try {
            $f = $cl.SendAsync([System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::Get, $r.Headers.Location)).GetAwaiter().GetResult()
            $body = $f.Content.ReadAsStringAsync().GetAwaiter().GetResult()
            $title = [regex]::Match($body, '<title>([^<]*)').Groups[1].Value
            W ("  [{0}] 跟随跳转 -> {1} 长度={2} 标题='{3}'" -f $tag, [int]$f.StatusCode, $body.Length, $title)
            $hints = @()
            foreach ($kw in @('下载', 'download', '不可用', '错误', 'error', '超时', 'libreoffice', '转换失败')) { if ($body -match [regex]::Escape($kw)) { $hints += $kw } }
            W ("  [{0}] 页面里出现的关键词: {1}" -f $tag, (($hints | Select-Object -Unique) -join ','))
        } catch { W ("  [{0}] 跟随跳转失败: {1}" -f $tag, $_.Exception.Message) }
    }
}

function PreviewHealth([string]$tag) {
    try { $r = Invoke-WebRequest ("http://127.0.0.1:$Port/health") -UseBasicParsing -TimeoutSec 6; W ("  [{0}] {1}/health -> {2}" -f $tag, $Port, $r.StatusCode) }
    catch { W ("  [{0}] {1}/health 失败: {2}" -f $tag, $Port, $_.Exception.Message) }
}

PreviewHealth 'before'
Probe 'before'

try {
    W ""
    W "== 模拟宕机：停站点 + 停应用池 =="
    try { Stop-Website -Name $SiteName -ErrorAction Stop; W ("  已停站点 " + $SiteName) } catch { W ("  停站点失败: " + $_.Exception.Message) }
    try { Stop-WebAppPool -Name $AppPool -ErrorAction Stop; W ("  已停应用池 " + $AppPool) } catch { W ("  停池失败: " + $_.Exception.Message) }
    Start-Sleep -Seconds 5
    PreviewHealth 'down'
    Probe 'down'
} finally {
    W ""
    W "== 恢复站点（finally 保证）=="
    try { Start-Website -Name $SiteName -ErrorAction Stop; W ("  已启动站点 " + $SiteName) } catch { W ("  启动站点失败(需人工检查): " + $_.Exception.Message) }
    try { Start-WebAppPool -Name $AppPool -ErrorAction SilentlyContinue | Out-Null; W ("  已启动池 " + $AppPool) } catch { }
    Start-Sleep -Seconds 8
}

PreviewHealth 'after'
Probe 'after'
W "drill-preview-down-done"
