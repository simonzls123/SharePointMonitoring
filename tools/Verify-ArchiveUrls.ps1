<#
.SYNOPSIS
把"可以直接点开的归档文件 URL"逐条验一遍（服务器身份 + Windows 集成认证），输出 HTTP 状态/大小/类型，
供人工接手核对（用户要"路径我自己去看"）。
#>
[CmdletBinding()]
param(
    [string[]]$Urls = @(
        'http://win-0hcos5to4j1/sites/ArchTest01/Shared Documents/deep-r3/deep-office-document.docx',
        'http://win-0hcos5to4j1/sites/ArchTest01/Shared Documents/deep-r3/deep-office-sheet.xlsx',
        'http://win-0hcos5to4j1/sites/ArchTest01/Shared Documents/deep-r3/deep-big-01.bin',
        'http://win-0hcos5to4j1/sites/ArchTest01/Shared Documents/whole-r1/a.bin',
        'http://win-0hcos5to4j1/sites/IncSyncTgtSite/UploadSpeedTest/speed-50mb.bin',
        'http://win-0hcos5to4j1/sites/IncSyncTgtSite/子目录/大文件50MB.bin',
        'http://win-0hcos5to4j1/sites/IncSyncTgtSite/DocLib/access-r90/access-f03.bin'
    ),
    [string]$LogPath = 'C:\SharePointMonitoring\tools\verify-archive-urls.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}
# 注意：一次性 HEAD（HttpWebRequest）会拿到 401 —— 只读代理在第一次匿名请求就拒绝，
# 需要客户端做 NTLM/Negotiate 握手后重试。Invoke-WebRequest -UseDefaultCredentials 会完成握手，
# 所以这里按"用户真实 GET"来验（等价于浏览器双击打开）。
foreach ($u in $Urls) {
    try {
        $r = Invoke-WebRequest -Uri $u -UseDefaultCredentials -UseBasicParsing -TimeoutSec 120
        $bytes = $r.Content
        if ($bytes -is [string]) { $bytes = [Text.Encoding]::UTF8.GetBytes($bytes) }
        $sha = (Get-FileHash -InputStream (New-Object IO.MemoryStream(, [byte[]]$bytes)) -Algorithm SHA256).Hash.ToLowerInvariant().Substring(0, 16)
        W ("{0}`n    HTTP {1} | 实际读到 {2:N0} 字节 | Content-Type {3} | SHA256 前 16 位 {4} | 只读头 {5}" -f
            $u, [int]$r.StatusCode, $bytes.Length, $r.Headers['Content-Type'], $sha, $r.Headers['X-Archive-ReadOnly'])
    } catch {
        $resp = $_.Exception.Response
        if ($resp) { W ("{0}`n    HTTP {1}（{2}）" -f $u, [int]$resp.StatusCode, $_.Exception.Message) }
        else { W ("{0}`n    失败：{1}" -f $u, $_.Exception.Message) }
    }
}
W 'verify-archive-urls-done'
