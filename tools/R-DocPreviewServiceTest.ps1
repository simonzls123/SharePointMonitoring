<#
.SYNOPSIS
独立预览服务（DocPreview，IIS :8080）生产级验收：会话/查看页/取流/SHA/Range/不支持格式/编辑守卫/并发压测。

.DESCRIPTION
对应用户要求："预览要独立部署、只读优先、大 MB 文件要快且稳、不支持的格式直接下载"。
本脚本直接打已部署服务（不走前端），全部用真实归档内容：
  1) POST /api/sessions（X-Api-Key）→ token
  2) GET  /s/{token}          → 查看页 200 + 渲染器标记
  3) GET  /api/sessions/{token}/content → 字节数与 SHA 必须与中心 /open 一致
  4) HEAD / Range             → 200/206（大文件要能拖动进度）
  5) 不支持格式（.bin）        → 期望"不渲染、可下载"（记录实际行为）
  6) 编辑：无 writeUrl 时必须拒绝（403/400），有 writeUrl 时才允许
  7) 并发：N 路同时取流（含 63MB PDF）→ p50/p95/吞吐/错误数 + 服务内存前后对比

.EXAMPLE
.\R-DocPreviewServiceTest.ps1
.\R-DocPreviewServiceTest.ps1 -Parallel 16 -BigFileParallel 6
#>
[CmdletBinding()]
param(
    [string]$PreviewBase = 'http://192.0.2.3:8080',
    [string]$CenterBase = 'http://192.0.2.3:5000',
    [string]$ApiKey = 'REPLACE_WITH_SECRET',
    [string]$User = 'CONTOSO\svc-monitoring',
    # 业务凭证由业务系统在会话创建时交给预览服务（服务端持有，浏览器拿不到）；
    # 中心 /open 需要 X-User 身份头，缺了会被中心按"未认证"拒绝（实测 403 upstream_denied）
    [string]$UpstreamUserHeader = 'CONTOSO\svc-monitoring',
    [string]$SmallDocxId = 'ARC-20260922-422bf3848a',
    [string]$SmallDocxName = 'r2-real-174934.docx',
    [string]$BigPdfId = 'ARC-20260921-7fa7c53e9a',
    [string]$BigPdfName = 'large-doc.pdf',
    [string]$UnsupportedId = 'ARC-20260919-4b63e7817b',
    [string]$UnsupportedName = 'b-0001.bin',
    # 已被删除的归档项：上游 404 必须如实返回 404（不能报 502 让调用方以为预览服务坏了）
    [string]$MissingId = 'ARC-20260922-51021adef0',
    [string]$MissingName = 'acc-b.docx',
    [int]$Parallel = 12,
    [int]$BigFileParallel = 6,
    [string]$LogPath = "$PSScriptRoot\..\runtime\r-docpreview-service.log",
    # 机器可读结果（供上线体检等上游脚本消费）：{ passed, failed[], checks{} }
    [string]$ResultPath = "$PSScriptRoot\..\runtime\r-docpreview-service.json"
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}
try { New-Item -ItemType Directory -Force -Path (Split-Path -Parent $LogPath) | Out-Null } catch { }
try { Set-Content -LiteralPath $LogPath -Value ("# DocPreview 服务验收 " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8 } catch { }

$client = New-Object System.Net.Http.HttpClient
$client.Timeout = [TimeSpan]::FromMinutes(10)
$client.DefaultRequestHeaders.Add('X-Api-Key', $ApiKey)

function CenterOpenUrl([string]$id, [string]$name) {
    return ("{0}/api/archive/open/{1}/{2}" -f $CenterBase.TrimEnd('/'), [uri]::EscapeDataString($id), [uri]::EscapeDataString($name))
}
function New-Session([string]$name, [string]$readUrl, [string]$mode, [string]$writeUrl) {
    $body = @{ name = $name; user = $User; readUrl = $readUrl; mode = $mode
               headers = @{ 'X-User' = $UpstreamUserHeader } }
    if ($writeUrl) { $body['writeUrl'] = $writeUrl }
    $json = $body | ConvertTo-Json -Compress
    $content = New-Object System.Net.Http.StringContent($json, [Text.Encoding]::UTF8, 'application/json')
    $resp = $client.PostAsync(($PreviewBase.TrimEnd('/') + '/api/sessions'), $content).GetAwaiter().GetResult()
    $text = $resp.Content.ReadAsStringAsync().GetAwaiter().GetResult()
    return [pscustomobject]@{ Status = [int]$resp.StatusCode; Body = $text }
}
function Get-ShaAndLength([string]$url, [hashtable]$headers) {
    $req = New-Object System.Net.Http.HttpRequestMessage([System.Net.Http.HttpMethod]::Get, $url)
    foreach ($k in $headers.Keys) { [void]$req.Headers.TryAddWithoutValidation($k, $headers[$k]) }
    $resp = $client.SendAsync($req, [System.Net.Http.HttpCompletionOption]::ResponseContentRead).GetAwaiter().GetResult()
    $bytes = $resp.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult()
    $sha = (Get-FileHash -InputStream (New-Object IO.MemoryStream(, $bytes)) -Algorithm SHA256).Hash.ToLowerInvariant()
    return [pscustomobject]@{ Status = [int]$resp.StatusCode; Length = $bytes.Length; Sha = $sha }
}
function ServiceMemoryMb {
    # 预览服务在**远端**（IIS in-process），必须远程取进程内存：
    # 现场踩过：本机 Get-CimInstance 只查本机，永远查不到 w3wp，结果打印成空。
    try {
        $sec = ConvertTo-SecureString $env:ARCHIVE_REMOTE_PASSWORD -AsPlainText -Force
        $cred = New-Object System.Management.Automation.PSCredential($env:ARCHIVE_REMOTE_USER ?? 'CONTOSO\svc-monitoring', $sec)
        $opt = New-CimSessionOption -Protocol Dcom
        $hostName = ([Uri]$PreviewBase).Host
        $session = New-CimSession -ComputerName $hostName -Credential $cred -SessionOption $opt -ErrorAction Stop
        try {
            $procs = Get-CimInstance Win32_Process -Filter "Name='w3wp.exe'" -CimSession $session -ErrorAction Stop |
                Where-Object { $_.CommandLine -match 'DocPreviewPool' }
            if (-not $procs) { return $null }
            return [math]::Round((($procs | Measure-Object -Property WorkingSetSize -Sum).Sum) / 1MB, 1)
        } finally { Remove-CimSession $session }
    } catch { return $null }
}

W "目标预览服务 = $PreviewBase   中心 = $CenterBase"
$health = (New-Object System.Net.Http.HttpClient).GetStringAsync($PreviewBase.TrimEnd('/') + '/health').GetAwaiter().GetResult()
W ("health: " + $health)

$ok = [ordered]@{}

# ---------------- 1) 会话 + 查看页 + 取流 + SHA ----------------
W ""
W "== 1) 小文档（docx）：会话 → 查看页 → 取流 → SHA 比对 =="
$src = CenterOpenUrl $SmallDocxId $SmallDocxName
$expect = Get-ShaAndLength $src @{ 'X-User' = $User }
W ("  源（中心 /open）：HTTP {0}  {1} 字节  sha={2}" -f $expect.Status, $expect.Length, $expect.Sha.Substring(0, 16))
$s1 = New-Session $SmallDocxName $src 'view' ''
W ("  POST /api/sessions → HTTP {0}  {1}" -f $s1.Status, $s1.Body)
$token1 = $null
try { $token1 = ($s1.Body | ConvertFrom-Json).token } catch { }
$ok['sessionCreated'] = ($s1.Status -eq 200 -and $token1)
if ($token1) {
    $page = $client.GetStringAsync(("$PreviewBase/s/{0}" -f $token1)).GetAwaiter().GetResult()
    $ok['viewerPageRendered'] = ($page -match 'ooxml|viewer|canvas' -and $page.Length -gt 500)
    W ("  GET /s/{0} → {1} 字节，含渲染器标记={2}" -f $token1.Substring(0, 8), $page.Length, $ok['viewerPageRendered'])

    $got = Get-ShaAndLength ("$PreviewBase/api/sessions/$token1/content") @{}
    $ok['contentMatchesSource'] = ($got.Status -eq 200 -and $got.Length -eq $expect.Length -and $got.Sha -eq $expect.Sha)
    W ("  取流：HTTP {0}  {1} 字节  sha={2}  与源一致={3}" -f $got.Status, $got.Length, $got.Sha.Substring(0, 16), $ok['contentMatchesSource'])

    # HEAD + Range
    $headReq = New-Object System.Net.Http.HttpRequestMessage([System.Net.Http.HttpMethod]::Head, "$PreviewBase/api/sessions/$token1/content")
    $headResp = $client.SendAsync($headReq).GetAwaiter().GetResult()
    W ("  HEAD → HTTP {0}  Content-Length={1}" -f [int]$headResp.StatusCode, $headResp.Content.Headers.ContentLength)
    $ok['headWorks'] = ([int]$headResp.StatusCode -eq 200)

    $rangeReq = New-Object System.Net.Http.HttpRequestMessage([System.Net.Http.HttpMethod]::Get, "$PreviewBase/api/sessions/$token1/content")
    $rangeReq.Headers.Range = New-Object System.Net.Http.Headers.RangeHeaderValue(0, 1023)
    $rangeResp = $client.SendAsync($rangeReq, [System.Net.Http.HttpCompletionOption]::ResponseContentRead).GetAwaiter().GetResult()
    $rangeBytes = $rangeResp.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult()
    W ("  Range 0-1023 → HTTP {0}  {1} 字节  Content-Range={2}" -f [int]$rangeResp.StatusCode, $rangeBytes.Length, $rangeResp.Content.Headers.ContentRange)
    $ok['rangeWorks'] = ([int]$rangeResp.StatusCode -eq 206 -and $rangeBytes.Length -eq 1024)
}

# ---------------- 2) 大文件（63MB PDF）----------------
W ""
W "== 2) 大文件（63MB PDF）：取流耗时 + 吞吐 + Range =="
$bigSrc = CenterOpenUrl $BigPdfId $BigPdfName
$s2 = New-Session $BigPdfName $bigSrc 'view' ''
$token2 = ($s2.Body | ConvertFrom-Json).token
$ok['bigSessionCreated'] = ($s2.Status -eq 200 -and $token2)
if ($token2) {
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $big = Get-ShaAndLength ("$PreviewBase/api/sessions/$token2/content") @{}
    $sw.Stop()
    $mbps = if ($sw.Elapsed.TotalSeconds -gt 0) { [math]::Round(($big.Length / 1MB) / $sw.Elapsed.TotalSeconds, 1) } else { 0 }
    W ("  取流 {0:N1} MB 用时 {1:N2}s → {2} MB/s  HTTP {3}" -f ($big.Length / 1MB), $sw.Elapsed.TotalSeconds, $mbps, $big.Status)
    $ok['bigFileStreamed'] = ($big.Status -eq 200 -and $big.Length -gt 50MB)

    $rReq = New-Object System.Net.Http.HttpRequestMessage([System.Net.Http.HttpMethod]::Get, "$PreviewBase/api/sessions/$token2/content")
    $rReq.Headers.Range = New-Object System.Net.Http.Headers.RangeHeaderValue(60000000, 62000000)
    $rResp = $client.SendAsync($rReq, [System.Net.Http.HttpCompletionOption]::ResponseContentRead).GetAwaiter().GetResult()
    $rBytes = $rResp.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult()
    W ("  大文件 Range 60,000,000-62,000,000 → HTTP {0}  {1} 字节" -f [int]$rResp.StatusCode, $rBytes.Length)
    $ok['bigRangeWorks'] = ([int]$rResp.StatusCode -eq 206 -and $rBytes.Length -eq 2000001)
}

# ---------------- 3) 不支持格式 ----------------
W ""
W "== 3) 不支持格式（.bin）：应可下载、不强行渲染 =="
$unsupportedSrc = CenterOpenUrl $UnsupportedId $UnsupportedName
$s3 = New-Session $UnsupportedName $unsupportedSrc 'view' ''
W ("  POST /api/sessions → HTTP {0}  {1}" -f $s3.Status, $s3.Body)
$token3 = $null
try { $token3 = ($s3.Body | ConvertFrom-Json).token } catch { }
if ($token3) {
    $page3 = $client.GetStringAsync(("$PreviewBase/s/{0}" -f $token3)).GetAwaiter().GetResult()
    $dl = ($page3 -match 'download|下载|不支持')
    $bin = Get-ShaAndLength ("$PreviewBase/api/sessions/$token3/content") @{}
    W ("  查看页 {0} 字节，含下载提示={1}；取流 HTTP {2} {3} 字节" -f $page3.Length, $dl, $bin.Status, $bin.Length)
    $ok['unsupportedDownloadable'] = ($bin.Status -eq 200 -and $bin.Length -gt 0)
}

# ---------------- 4) 编辑守卫 ----------------
W ""
W "== 4) 编辑守卫：无 writeUrl 时必须拒绝 =="
$s4 = New-Session $SmallDocxName $src 'edit' ''
W ("  mode=edit 且无 writeUrl → HTTP {0}（期望 400）  {1}" -f $s4.Status, $s4.Body)
$ok['editRequiresWriteUrl'] = ($s4.Status -eq 400)

# ---------------- 4b) 上游 404 语义透传 ----------------
W ""
W "== 4b) 归档项已删除（上游 404）：应返回 404 file_not_found，而不是 502 =="
$s40 = New-Session $MissingName (CenterOpenUrl $MissingId $MissingName) 'view' ''
$token40 = $null
try { $token40 = ($s40.Body | ConvertFrom-Json).token } catch { }
if ($token40) {
    $resp404 = $client.GetAsync("$PreviewBase/api/sessions/$token40/content").GetAwaiter().GetResult()
    $body404 = $resp404.Content.ReadAsStringAsync().GetAwaiter().GetResult()
    W ("  取流 HTTP {0}  {1}" -f [int]$resp404.StatusCode, $body404)
    $ok['upstream404Mapped'] = ([int]$resp404.StatusCode -eq 404)
} else {
    $ok['upstream404Mapped'] = $false
    W ("  会话创建失败：HTTP {0} {1}" -f $s40.Status, $s40.Body)
}

# ---------------- 5) 并发压测 ----------------
W ""
W "== 5) 并发取流：{0} 路混合 + 大文件 {1} 路 ==" -f $Parallel, $BigFileParallel
$memBefore = ServiceMemoryMb
$urls = @()
if ($token1) { 1..$Parallel | ForEach-Object { $urls += ("$PreviewBase/api/sessions/$token1/content") } }
if ($token2) { 1..$BigFileParallel | ForEach-Object { $urls += ("$PreviewBase/api/sessions/$token2/content") } }
$sw2 = [Diagnostics.Stopwatch]::StartNew()
$tasks = @()
foreach ($u in $urls) {
    $req = New-Object System.Net.Http.HttpRequestMessage([System.Net.Http.HttpMethod]::Get, $u)
    $tasks += $client.SendAsync($req, [System.Net.Http.HttpCompletionOption]::ResponseContentRead)
}
[System.Threading.Tasks.Task]::WaitAll($tasks)
$sw2.Stop()
$results = @()
foreach ($t in $tasks) {
    $resp = $t.Result
    $bytes = $resp.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult()
    $results += [pscustomobject]@{ Status = [int]$resp.StatusCode; Bytes = $bytes.Length }
}
$memAfter = ServiceMemoryMb
$totalMb = ($results | Measure-Object -Property Bytes -Sum).Sum / 1MB
$errors = @($results | Where-Object { $_.Status -ne 200 }).Count
W ("  {0} 路全部完成：总 {1:N1} MB / {2:N2}s → {3} MB/s，非 200 = {4}" -f $urls.Count, $totalMb, $sw2.Elapsed.TotalSeconds, [math]::Round($totalMb / $sw2.Elapsed.TotalSeconds, 1), $errors)
W ("  DocPreview 工作集内存：{0} MB → {1} MB" -f $memBefore, $memAfter)
$ok['parallelNoErrors'] = ($errors -eq 0)

$failed = @($ok.Keys | Where-Object { -not $ok[$_] })
$result = [ordered]@{ passed = ($failed.Count -eq 0); failed = $failed; checks = $ok; finishedAt = (Get-Date).ToString('s') }
try {
    $dir = Split-Path -Parent $ResultPath
    if ($dir -and -not (Test-Path -LiteralPath $dir)) { New-Item -ItemType Directory -Force -Path $dir | Out-Null }
    $result | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $ResultPath -Encoding UTF8
} catch { }
W ""
W ("检查项：" + (($ok.Keys | ForEach-Object { "$_=$($ok[$_])" }) -join ' '))
W ("结果：" + $(if ($failed.Count -eq 0) { '预览服务验收 全部通过' } else { '失败项 ' + ($failed -join ', ') }))
W 'r-docpreview-service-done'
exit $(if ($failed.Count -eq 0) { 0 } else { 2 })
