<#
.SYNOPSIS
诊断"访问热度条件"演练的前置建数据步骤（建文件夹 + 6×2MB 文件 + 回填修改时间），逐步打印错误行号。
#>
[CmdletBinding()]
param(
    [string]$SiteUrl = 'http://win-0hcos5to4j1/sites/IncSyncTgtSite',
    [string]$FolderName = 'AccessTest-R90',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\diag-access-setup.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}
try { Add-PSSnapin Microsoft.SharePoint.PowerShell -ErrorAction Stop; W '已加载 SharePoint 管理单元' }
catch { W ('加载 SharePoint 管理单元失败：' + $_.Exception.Message) }
W ("当前身份：{0}" -f [System.Security.Principal.WindowsIdentity]::GetCurrent().Name)
$site = $null; $web = $null
try {
    $site = New-Object Microsoft.SharePoint.SPSite($SiteUrl)
    W ("SPSite 打开：{0}" -f $site.Url)
    $web = $site.OpenWeb()
    W ("SPWeb：{0}" -f $web.Url)
    $folderRel = "/sites/IncSyncTgtSite/$FolderName"
    $folder = $web.GetFolder($folderRel)
    if (-not $folder.Exists) { [void]$web.Folders.Add($folderRel); W ("已建文件夹 {0}" -f $folderRel) }
    else { W ("文件夹已存在 {0}" -f $folderRel) }
    $rnd = New-Object Random 90
    for ($i = 1; $i -le 6; $i++) {
        $name = "access-f$('{0:d2}' -f $i).bin"
        $bytes = New-Object byte[] (2 * 1024 * 1024)
        $rnd.NextBytes($bytes)
        $url = "$folderRel/$name"
        W ("  [{0}] 准备写入 {1}（{2} 字节）" -f $i, $url, $bytes.Length)
        try {
            $f = $web.Files.Add($url, $bytes, $true)
            W ("       Files.Add 返回 = {0}" -f $(if ($null -eq $f) { '$null' } else { $f.ServerRelativeUrl }))
        } catch {
            W ("       Files.Add 失败：{0}（行 {1}）" -f $_.Exception.Message, $_.InvocationInfo.ScriptLineNumber)
            continue
        }
        $f2 = $web.GetFile($url)
        W ("       GetFile = {0}；Item 为 null? {1}" -f $(if ($null -eq $f2) { '$null' } else { $f2.ServerRelativeUrl }), ($null -eq $f2.Item))
        try {
            $it = $f2.Item
            if ($null -eq $it) { W '       Item 为 $null，跳过修改时间回填' }
            else { $it['Modified'] = (Get-Date).AddDays(-30); $it.Update(); W '       已回填修改时间为 30 天前' }
        } catch {
            W ("       回填修改时间失败：{0}（行 {1}）" -f $_.Exception.Message, $_.InvocationInfo.ScriptLineNumber)
        }
    }
    W ("文件夹现有文件数：{0}" -f $web.GetFolder($folderRel).Files.Count)
} catch {
    W ("异常：{0}" -f $_.Exception.Message)
    W ("  失败行号：{0}；语句：{1}" -f $_.InvocationInfo.ScriptLineNumber, ($_.InvocationInfo.Line -replace '\s+', ' '))
} finally {
    if ($web) { $web.Dispose() }
    if ($site) { $site.Dispose() }
}
W 'diag-access-setup-done'
