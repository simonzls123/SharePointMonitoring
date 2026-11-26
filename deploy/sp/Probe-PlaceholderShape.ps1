<#
.SYNOPSIS
看"归档占位"在 SP 端到底长什么样：文件名/扩展名/长度/内容类型/前若干字节/相关字段。

.DESCRIPTION
只读。用来回答"归档之后用户在文档库里看到的到底是什么"：
  · 文件名与扩展名是否保留（Office 客户端会按扩展名决定用什么程序打开）；
  · 字节长度是不是占位体（几百字节）而不是正文；
  · 前 256 字节的内容（占位体通常是 HTML/URL/文本提示）；
  · 文档库项上是否带着归档字段（OpenUrl / ArchiveId 等自定义列）。

.EXAMPLE
.\tools\Run-OnSharePoint.ps1 -ScriptPath deploy\sp\Probe-PlaceholderShape.ps1 `
    -ScriptArguments '-FolderRel "/sites/CodexArchive/Shared Documents/agent2-r1"' `
    -RemoteHost WIN-BTK47LMFDFJ -LogFile C:\SharePointMonitoring\tools\probe-placeholder.log -LogDoneMarker probe-placeholder-done
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$FolderRel,
    [string]$SiteUrl = '',
    [int]$HeadBytes = 256,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\probe-placeholder.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# 占位形态 " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8
Add-PSSnapin Microsoft.SharePoint.PowerShell -ErrorAction SilentlyContinue

if (-not $SiteUrl) {
    # 由 FolderRel 反推站点集：取 /sites/<name> 前缀
    $m = [regex]::Match($FolderRel, '^(https?://[^/]+/sites/[^/]+)')
    if ($m.Success) { $SiteUrl = $m.Groups[1].Value } else { $SiteUrl = 'http://' + $env:COMPUTERNAME.ToLowerInvariant() }
}
W ("站点=" + $SiteUrl + "  文件夹=" + $FolderRel)
try {
    $site = New-Object Microsoft.SharePoint.SPSite($SiteUrl)
    try {
        $web = $site.OpenWeb()
        try {
            $folder = $web.GetFolder($FolderRel)
            if (-not $folder.Exists) { W '!!! 文件夹不存在'; W 'probe-placeholder-done'; return }
            W ("文件数 = " + $folder.Files.Count)
            W ''
            foreach ($f in $folder.Files) {
                W ("文件: " + $f.Name)
                W ("   长度={0:n0}B  修改={1:yyyy-MM-dd HH:mm}  内容类型={2}" -f $f.Length, $f.TimeLastModified, $f.Item.ContentType.Name)
                $bytes = $null
                try { $bytes = $f.OpenBinary() } catch { W ('   读字节失败: ' + $_.Exception.Message) }
                if ($bytes -and $bytes.Length -gt 0) {
                    $hexN = [Math]::Min(16, $bytes.Length)
                    W ("   前 {0} 字节(hex): {1}" -f $hexN, (([BitConverter]::ToString($bytes, 0, $hexN)) -replace '-', ' '))
                    # 占位体可能是 UTF-8 / UTF-16LE / ANSI；按"能解出最多可打印字符"挑一个来显示
                    # 判定顺序也很重要：UTF-16LE 能把合法 UTF-8 文本"解出一堆可打印的中日韩字符"，
                    # 用"可打印率"排序会误判成 UTF16LE（第一版就是这样，输出全是乱码）。
                    # 先用**严格 UTF-8**（遇到非法字节就抛）判定：能解通就用 UTF-8。
                    $best = $null; $bestScore = -1; $bestName = ''
                    $strictUtf8 = New-Object Text.UTF8Encoding($false, $true)
                    try {
                        $best = $strictUtf8.GetString($bytes); $bestName = 'UTF8'; $bestScore = 1.0
                    } catch {
                        $candidates = @{
                            'UTF16LE' = [Text.Encoding]::Unicode.GetString($bytes)
                            'ANSI'    = [Text.Encoding]::Default.GetString($bytes)
                        }
                        foreach ($k in $candidates.Keys) {
                            $s = $candidates[$k]
                            $printable = ($s.ToCharArray() | Where-Object { [int]$_ -ge 32 -and [int]$_ -lt 127 -or [int]$_ -gt 0x2000 }).Count
                            $score = if ($s.Length -gt 0) { $printable / $s.Length } else { 0 }
                            if ($score -gt $bestScore) { $bestScore = $score; $best = $s; $bestName = $k }
                        }
                    }
                    $n = [Math]::Min($HeadBytes, $best.Length)
                    # 注意：正则里的控制字符要用**正则级转义**（\x00-\x08…），
                    # 不能在 PowerShell 双引号里写 `` `x08 `` —— PowerShell 只认 `` `0 ``/`` `b `` 这类，
                    # `` `x08 `` 会原样变成 "x08"，于是字符类里出现 'E'-'x' 这种区间 → **把可见字符全替换成点**
                    # （第一版就是这个错，输出整行点，白跑几轮才发现）
                    $text = ($best.Substring(0, $n) -replace '[\x00-\x08\x0B\x0C\x0E-\x1F]', '.')
                    W ("   内容（按 {0} 解码，可打印率 {1:P0}，前 {2} 字符）: {3}" -f $bestName, $bestScore, $n, $text)
                }
                # 自定义列：把非空且名字像归档字段的都打出来
                foreach ($field in $f.Item.Fields) {
                    if ($field.InternalName -match '(?i)archive|openurl|shortcut|placeholder|preview') {
                        $v = ''
                        try { $v = [string]$f.Item[$field.InternalName] } catch { }
                        if ($v) { W ("   列 {0} = {1}" -f $field.InternalName, $v) }
                    }
                }
                W ''
            }
            W '=== 文档库内容类型 ==='
            foreach ($ct in $folder.ParentList.ContentTypes) { W ('   ' + $ct.Name + ' | id=' + $ct.Id) }
        } finally { $web.Dispose() }
    } finally { $site.Dispose() }
} catch { W ('!!! 异常: ' + $_.Exception.Message) }
W 'probe-placeholder-done'
