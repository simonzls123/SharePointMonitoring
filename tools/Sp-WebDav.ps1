<#
.SYNOPSIS
用 WebDAV(HTTP) 访问 SharePoint 文档库：列目录 / 读文件头 / PUT 上传。（本机 curl 无 NTLM，故用 HttpClient）

.DESCRIPTION
现场验证用：确认"文件是否存在、大小多少、占位是否只读"。
凭据默认 CONTOSO\svc-monitoring（可用 -User/-Password 覆盖）。

.EXAMPLE
.\Sp-WebDav.ps1 -Action List -Url 'http://192.0.2.3/sites/ArchTest01/Shared Documents/dp-demo'
.\Sp-WebDav.ps1 -Action Head -Url 'http://192.0.2.3/sites/ArchTest01/Shared Documents/dp-demo/e2e-drill-small.docx'
.\Sp-WebDav.ps1 -Action Put  -Url 'http://192.0.2.3/sites/ArchTest01/Shared Documents/dp-demo/x.docx' -Path C:\tmp\x.docx
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][ValidateSet('List', 'Head', 'Get', 'Put', 'Delete')][string]$Action,
    [Parameter(Mandatory = $true)][string]$Url,
    [string]$Path,
    [string]$User = 'CONTOSO\svc-monitoring',
    [string]$Password = 'REPLACE_WITH_SECRET',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\sp-webdav.log'
)
$ErrorActionPreference = 'Stop'
function W([string]$m) {
    Write-Host $m
    try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { }
}
Set-Content -LiteralPath $LogPath -Value ("# WebDAV {0} {1} @ {2}" -f $Action, $Url, (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8

$handler = New-Object System.Net.Http.HttpClientHandler
$handler.Credentials = New-Object System.Net.NetworkCredential($User.Split('\')[-1], $Password, $User.Split('\')[0])
$handler.PreAuthenticate = $true
$client = New-Object System.Net.Http.HttpClient($handler)
$client.Timeout = [TimeSpan]::FromMinutes(10)

switch ($Action) {
    'List' {
        $req = New-Object System.Net.Http.HttpRequestMessage((New-Object System.Net.Http.HttpMethod('PROPFIND')), $Url)
        $req.Headers.Add('Depth', '1')
        $resp = $client.SendAsync($req).GetAwaiter().GetResult()
        $body = $resp.Content.ReadAsStringAsync().GetAwaiter().GetResult()
        W ("PROPFIND -> {0}" -f [int]$resp.StatusCode)
        $xml = [xml]$body
        foreach ($r in $xml.multistatus.response) {
            $href = [string]$r.href
            $len = ''
            $locked = ''
            foreach ($p in $r.propstat.prop.PSObject.Properties) {
                if ($p.Name -like '*getcontentlength') { $len = $p.Value }
                if ($p.Name -like '*lockdiscovery') { if ($p.Value -and $p.Value.ToString().Trim()) { $locked = 'LOCKED' } }
            }
            if ($href) { W ("  {0}  {1}  {2}" -f $href, $len, $locked) }
        }
    }
    'Head' {
        $req = New-Object System.Net.Http.HttpRequestMessage([System.Net.Http.HttpMethod]::Head, $Url)
        $resp = $client.SendAsync($req).GetAwaiter().GetResult()
        # Allow / Content-Length / Content-Type 都是**内容头**（HttpContentHeaders），
        # 对 $resp.Headers 调 Contains('Allow') 会抛 "Misused header name, 'Allow'"
        # （2026-09-22 实测踩过），必须走 $resp.Content.Headers。
        $allow = if ($resp.Content.Headers.Contains('Allow')) { ($resp.Content.Headers.GetValues('Allow') -join '') } else { '未知' }
        W ("HEAD -> {0}  Content-Length={1}  Content-Type={2}  只读标记={3}  可写={4}" -f `
                [int]$resp.StatusCode, $resp.Content.Headers.ContentLength, $resp.Content.Headers.ContentType,
            $(if ($resp.Headers.Contains('X-Archive-ReadOnly')) { 'X-Archive-ReadOnly=1' } else { '无' }),
            $allow)
    }
    'Get' {
        $resp = $client.GetAsync($Url).GetAwaiter().GetResult()
        $bytes = $resp.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult()
        W ("GET -> {0}  字节={1}" -f [int]$resp.StatusCode, $bytes.Length)
    }
    'Put' {
        if (-not $Path -or -not (Test-Path -LiteralPath $Path)) { throw "缺少 -Path 或文件不存在" }
        $content = New-Object System.Net.Http.ByteArrayContent([System.IO.File]::ReadAllBytes($Path))
        $resp = $client.PutAsync($Url, $content).GetAwaiter().GetResult()
        W ("PUT -> {0}  ({1} 字节)" -f [int]$resp.StatusCode, (Get-Item -LiteralPath $Path).Length)
    }
    'Delete' {
        $resp = $client.DeleteAsync($Url).GetAwaiter().GetResult()
        W ("DELETE -> {0}" -f [int]$resp.StatusCode)
    }
}
$client.Dispose()
W 'sp-webdav-done'
