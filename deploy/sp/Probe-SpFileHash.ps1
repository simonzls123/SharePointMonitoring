<#
.SYNOPSIS
在 SP 服务器上直接读某个文件的字节长度与 SHA256（SOM 口径，绕过 HTTP/WebDAV 客户端缓存）。

.DESCRIPTION
用于验证"归档占位 / 还原结果"到底是哪一份字节：
  · 归档后：应该是几百字节的占位存根；
  · 还原后：应该回到正文，且 SHA256 与归档中心记录一致。

.EXAMPLE
.\tools\Run-OnSharePoint.ps1 -ScriptPath deploy\sp\Probe-SpFileHash.ps1 `
    -ScriptArguments '-SiteUrl http://192.0.2.4/sites/CodexArchive -Files "/sites/CodexArchive/Shared Documents/agent2-r1/real-word-small.docx"' `
    -RemoteHost WIN-BTK47LMFDFJ -LogFile C:\SharePointMonitoring\tools\probe-sphash.log -LogDoneMarker probe-sphash-done
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$SiteUrl,
    [Parameter(Mandatory = $true)][string[]]$Files,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\probe-sphash.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# SP 文件字节 " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8
Add-PSSnapin Microsoft.SharePoint.PowerShell -ErrorAction SilentlyContinue
try {
    $site = New-Object Microsoft.SharePoint.SPSite($SiteUrl)
    try {
        $web = $site.OpenWeb()
        try {
            foreach ($f in $Files) {
                foreach ($p in ([string]$f -split '[,;|]')) {
                    $rel = $p.Trim()
                    if (-not $rel) { continue }
                    $file = $web.GetFile($rel)
                    if (-not $file.Exists) { W ("  MISSING  " + $rel); continue }
                    $bytes = $file.OpenBinary()
                    $sha = (([BitConverter]::ToString(([Security.Cryptography.SHA256]::Create().ComputeHash($bytes)))).Replace('-','')).ToLowerInvariant()
                    W ("  {0,12:n0}B  sha256={1}  {2}" -f $bytes.Length, $sha, $rel)
                }
            }
        } finally { $web.Dispose() }
    } finally { $site.Dispose() }
} catch { W ('!!! 异常: ' + $_.Exception.Message) }
W 'probe-sphash-done'
