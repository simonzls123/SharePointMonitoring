<#
.SYNOPSIS
只读：列出 acc-real / acc-real2 文件夹里每个文件的真实长度、是否占位、以及前 40 字节。

.DESCRIPTION
用于核对"造数据脚本写进去的 945 字节"与"归档项记录的 8772 字节"为何不一致。
#>
[CmdletBinding()]
param(
    [string]$SiteUrl = 'http://win-0hcos5to4j1/sites/ArchTest01',
    # 逗号分隔（用 -File 传数组参数在计划任务包装脚本里会被吃掉，实测 -Folders 收不到值）
    [string]$Folders = '/sites/ArchTest01/Shared Documents/acc-real4,/sites/ArchTest01/Shared Documents/acc-real5',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\diag-access-test-files.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    Write-Host $m
    try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { }
}
try { Set-Content -LiteralPath $LogPath -Value ("# diag access test files " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8 } catch { }
W ("参数: SiteUrl=[{0}] Folders=[{1}] LogPath=[{2}]" -f $SiteUrl, $Folders, $LogPath)

$site = $null; $web = $null
try {
    Add-PSSnapin Microsoft.SharePoint.PowerShell -ErrorAction Stop
    W '已加载 SharePoint 管理单元'
    $site = New-Object Microsoft.SharePoint.SPSite($SiteUrl)
    W ('SPSite 打开: ' + $site.Url)
    $web = $site.OpenWeb()
    W ('SPWeb: ' + $web.Url)

    $folderList = @()
    # 参数里不能出现空格（cmd 包装脚本按空格拆参数），也不能用 %20
    # （cmd 会把 %2 当成第 2 个参数引用 → 实测 /Shared%20Documents/ 变成 /Shared0Documents/）。
    # 约定：用 ~~ 代表路径里的空格。
    foreach ($part in ([string]$Folders -split '[,;|]')) {
        $v = $part.Trim().Trim("'").Replace('~~', ' ').Replace('%20', ' ')
        if ($v) { $folderList += $v }
    }
    W ("folderList.Count=" + $folderList.Count)
    foreach ($fd in $folderList) {
        W ('== ' + $fd + ' ==')
        $folder = $web.GetFolder($fd)
        if (-not $folder.Exists) { W '  （不存在）'; continue }
        foreach ($f in $folder.Files) {
            $head = ''
            try {
                $b = $f.OpenBinary()
                $n = [Math]::Min(40, $b.Length)
                $head = [Text.Encoding]::UTF8.GetString($b, 0, $n).Replace("`r", ' ').Replace("`n", ' ')
            } catch { $head = '(' + $_.Exception.Message + ')' }
            W ('  {0,-18} Length={1,-8} Modified={2:yyyy-MM-dd HH:mm} head={3}' -f $f.Name, $f.Length, $f.TimeLastModified, $head)
        }
    }
} catch {
    W ('异常: ' + $_.Exception.Message)
    W ('  行 ' + $_.InvocationInfo.ScriptLineNumber + ': ' + ($_.InvocationInfo.Line -replace '\s+', ' '))
} finally {
    if ($web) { try { $web.Dispose() } catch { } }
    if ($site) { try { $site.Dispose() } catch { } }
}
W 'diag-access-test-files-done'
