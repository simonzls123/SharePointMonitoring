<#
.SYNOPSIS
到期处置演练的造数：在指定文档库建一个探针文件（修改时间回填 30 天前），并把路径打印出来。

.DESCRIPTION
配合"保留期到期 → Expired → 人工确认 DELETE → Disposed"演练使用（PRD v3 R12）。
探针文件是**一次性**的，处置演练会把它连同归档内容一起删掉。
#>
[CmdletBinding()]
param(
    [string]$SiteUrl = 'http://win-0hcos5to4j1/sites/ArchTest01',
    [string]$LibraryRel = '/sites/ArchTest01/Shared Documents',
    [string]$FolderName = 'dispose-r1',
    [string]$FileName = 'dispose-probe.docx',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\r-disposition-probe.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    Write-Host $m
    try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { }
}
try { Add-Type -AssemblyName System.IO.Compression -ErrorAction Stop } catch { }
try { Set-Content -LiteralPath $LogPath -Value ("# disposition probe setup " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8 } catch { }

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

$site = $null; $web = $null
try {
    Add-PSSnapin Microsoft.SharePoint.PowerShell -ErrorAction SilentlyContinue
    $site = New-Object Microsoft.SharePoint.SPSite($SiteUrl)
    $web = $site.OpenWeb()
    $folderRel = ($LibraryRel.TrimEnd('/') + '/' + $FolderName)
    $folder = $web.GetFolder($folderRel)
    if (-not $folder.Exists) { [void]$web.Folders.Add($folderRel) }
    $url = "$folderRel/$FileName"
    $bytes = New-DocxBytes ('处置演练探针 ' + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'))
    [void]$web.Files.Add($url, $bytes, $true)
    $f = $web.GetFile($url)
    if ($null -ne $f.Item) { $f.Item['Modified'] = (Get-Date).AddDays(-30); $f.Item.Update() }
    W ('已建探针：' + $url + '（' + $bytes.Length + ' 字节，修改时间回填 30 天前）')
    W ('SITE_URL=' + $SiteUrl)
    W ('FOLDER_REL=' + $folderRel)
    W ('FILE_URL=' + $url)
} catch {
    W ('异常：' + $_.Exception.Message)
    W ('  行 ' + $_.InvocationInfo.ScriptLineNumber)
} finally {
    if ($web) { try { $web.Dispose() } catch { } }
    if ($site) { try { $site.Dispose() } catch { } }
}
W 'r-disposition-probe-done'
