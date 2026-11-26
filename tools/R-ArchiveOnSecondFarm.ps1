<#
.SYNOPSIS
第二台农场（WIN-BTK47LMFDFJ / 192.0.2.4）归档链路真机验收：造文件 → 现场 Agent 自动归档 →
读占位 → 中心 /open 取回内容 → 给出可人工核对的三处地址（SP 页面 / 中心 / WebDAV）。

.DESCRIPTION
现场背景：这台的 IP 从 192.0.2.1 变成 192.0.2.4（SP 自己把 Web 应用地址也改了），
老 URL 的引用会让 SOM 复核/归档/还原全部报"找不到 SPSite 对象"。
本脚本用于确认"改完 IP 之后这台农场的归档链路仍然完整"。

提示：参数里不能有空格（计划任务包装脚本按空格拆参数），路径空格用 ~~ 代替。
#>
[CmdletBinding()]
param(
    [string]$SiteUrl = 'http://192.0.2.4/sites/CodexArchive',
    [string]$LibraryRel = '/sites/CodexArchive/Shared Documents',
    [string]$FolderName = 'dp2-demo',
    [string]$CenterBaseUrl = 'http://192.0.2.3:5000',
    [string]$AgentDir = 'C:\SharePointMonitoring\_src\src\Access.Collector',
    [int]$WaitSeconds = 600,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\r-archive2.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}
try { Set-Content -LiteralPath $LogPath -Value ("# R-ArchiveOnSecondFarm " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8 } catch { }
try { Add-Type -AssemblyName System.IO.Compression -ErrorAction Stop } catch { }
try { Add-Type -AssemblyName System.Net.Http -ErrorAction Stop } catch { }

function Add-ZipEntry($zip, [string]$name, [string]$text) {
    $e = $zip.CreateEntry($name, [System.IO.Compression.CompressionLevel]::Optimal)
    $s = $e.Open(); $b = [Text.Encoding]::UTF8.GetBytes($text); $s.Write($b, 0, $b.Length); $s.Close()
}
function New-DocxBytes([string]$text) {
    $ct = '<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/><Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/></Types>'
    $rels = '<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="word/document.xml"/></Relationships>'
    $doc = '<?xml version="1.0" encoding="UTF-8" standalone="yes"?><w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:body><w:p><w:r><w:t>' + $text + '</w:t></w:r></w:p></w:body></w:document>'
    $tmp = Join-Path $env:TEMP ([guid]::NewGuid().ToString('N') + '.docx')
    $fs = [System.IO.File]::Open($tmp, [System.IO.FileMode]::Create, [System.IO.FileAccess]::ReadWrite)
    $zip = New-Object System.IO.Compression.ZipArchive($fs, [System.IO.Compression.ZipArchiveMode]::Create, $true)
    Add-ZipEntry $zip '[Content_Types].xml' $ct
    Add-ZipEntry $zip '_rels/.rels' $rels
    Add-ZipEntry $zip 'word/document.xml' $doc
    $zip.Dispose(); $fs.Dispose()
    $bytes = [System.IO.File]::ReadAllBytes($tmp)
    Remove-Item -LiteralPath $tmp -Force -ErrorAction SilentlyContinue
    return $bytes
}
function CenterGet([string]$path) {
    Invoke-RestMethod -Uri ($CenterBaseUrl + $path) -Headers @{ 'X-User' = 'CONTOSO\svc-monitoring'; 'X-Role' = 'SystemAdmin' } -TimeoutSec 120
}

$site = $null; $web = $null
try {
    Add-PSSnapin Microsoft.SharePoint.PowerShell -ErrorAction SilentlyContinue
    $site = New-Object Microsoft.SharePoint.SPSite($SiteUrl)
    W ('SPSite 打开 OK: ' + $site.Url)
    $web = $site.OpenWeb()
    $folderRel = ($LibraryRel.TrimEnd('/') + '/' + $FolderName)
    $name = 'r2-real-' + (Get-Date -Format 'HHmmss') + '.docx'
    $url = "$folderRel/$name"
    $bytes = New-DocxBytes ('second farm archive round ' + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'))
    [void]$web.Files.Add($url, $bytes, $true)
    $f = $web.GetFile($url)
    $stored = $f.OpenBinary()
    $f.Item['Modified'] = (Get-Date).AddDays(-30)
    $f.Item.Update()
    W ("已建文件 {0}：上传 {1} 字节，SP {2} 字节，修改时间回填 30 天前" -f $name, $bytes.Length, $stored.Length)

    $deadline = (Get-Date).AddSeconds($WaitSeconds)
    $archiveId = $null
    while ((Get-Date) -lt $deadline) {
        Start-Sleep -Seconds 15
        $cur = $web.GetFile($url)
        if (-not $cur.Exists) { W '  文件消失（异常）'; break }
        $b = $cur.OpenBinary()
        if ($b.Length -gt 4096) { W ("  等待归档… 当前 {0} 字节（未归档）" -f $b.Length); continue }
        $text = [Text.Encoding]::UTF8.GetString($b)
        if ($text.StartsWith('[SPS-ARCHIVED-V1]')) {
            foreach ($line in ($text -split "`r?`n")) { if ($line.StartsWith('ArchiveId=')) { $archiveId = $line.Substring('ArchiveId='.Length).Trim() } }
            W ("  已归档：占位 {0} 字节，ArchiveId={1}" -f $b.Length, $archiveId)
            break
        }
        W ('  等待归档… 文件头异常：' + $text.Substring(0, [Math]::Min(40, $text.Length)))
    }

    if ($archiveId) {
        W ''
        W '== 中心台账 =='
        try {
            $item = CenterGet ('/api/archive/items/' + [uri]::EscapeDataString($archiveId))
            W ('  status=' + $item.status + ' fileName=' + $item.fileName + ' sha256=' + $item.sha256 + ' site=' + $item.siteUrl)
        } catch { W ('  查询失败：' + $_.Exception.Message) }

        W ''
        W '== 中心 /open（真机取回内容） =='
        $openUrl = "$CenterBaseUrl/api/archive/open/$([uri]::EscapeDataString($archiveId))/$([uri]::EscapeDataString($name))"
        try {
            $handler = New-Object System.Net.Http.HttpClientHandler
            $handler.UseProxy = $false; $handler.UseDefaultCredentials = $true
            $http = New-Object System.Net.Http.HttpClient($handler)
            $gq = New-Object System.Net.Http.HttpRequestMessage([System.Net.Http.HttpMethod]::Get, $openUrl)
            [void]$gq.Headers.TryAddWithoutValidation('X-User', 'CONTOSO\svc-monitoring')
            $r = $http.SendAsync($gq, [System.Net.Http.HttpCompletionOption]::ResponseContentRead).GetAwaiter().GetResult()
            $body = $r.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult()
            $sha = (Get-FileHash -InputStream (New-Object IO.MemoryStream(, $body)) -Algorithm SHA256).Hash.ToLowerInvariant()
            W ('  HTTP {0}  长度 {1}  SHA {2}' -f [int]$r.StatusCode, $body.Length, $sha)
            $http.Dispose(); $handler.Dispose()
        } catch { W ('  /open 失败：' + $_.Exception.Message) }

        W ''
        W '== SP 页面直接取（浏览器/WebDAV 走的就是这条） =='
        $spUrl = ($SiteUrl.TrimEnd('/') + $url.Substring(([Uri]$SiteUrl).AbsolutePath.TrimEnd('/').Length))
        try {
            $handler = New-Object System.Net.Http.HttpClientHandler
            $handler.UseProxy = $false; $handler.UseDefaultCredentials = $true; $handler.AllowAutoRedirect = $false
            $http = New-Object System.Net.Http.HttpClient($handler)
            $r = $http.GetAsync($spUrl).GetAwaiter().GetResult()
            $body = $r.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult()
            $ctText = ''
            if ($r.Content.Headers.ContentType) { $ctText = $r.Content.Headers.ContentType.ToString() }
            W ('  GET {0}' -f $spUrl)
            W ('    -> HTTP {0}  长度 {1}  Content-Type={2}' -f [int]$r.StatusCode, $body.Length, $ctText)
            if ($r.Headers.Location) { W ('    Location=' + $r.Headers.Location) }
            $http.Dispose(); $handler.Dispose()
        } catch { W ('  SP 取回失败：' + $_.Exception.Message) }

        W ''
        W '== 人工核对地址 =='
        W ('  SP 页面   : ' + $spUrl)
        W ('  中心台账  : ' + $CenterBaseUrl + '/#/archive  （搜索 ' + $archiveId + '）')
        W ('  中心直取  : ' + $openUrl)
        $unc = '\\' + ([Uri]$SiteUrl).Host + ($url -replace '/', '\')
        W ('  WebDAV    : ' + $unc + '  （映射 http://' + ([Uri]$SiteUrl).Host + '/sites/CodexArchive 后可双击打开）')
    } else {
        W '!!! 超时未归档，请检查 DP-AGENT-2 日志与中心策略 60'
    }
} catch {
    W ('异常: ' + $_.Exception.Message)
    W ('  行 ' + $_.InvocationInfo.ScriptLineNumber + ': ' + ($_.InvocationInfo.Line -replace '\s+', ' '))
} finally {
    if ($web) { try { $web.Dispose() } catch { } }
    if ($site) { try { $site.Dispose() } catch { } }
}
W 'r-archive2-done'
