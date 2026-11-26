<#
.SYNOPSIS
用 SOM 列出指定文档库/文件夹的文件（名称 + 长度 + 修改时间），用于核对归档/还原后的真实落盘情况。
#>
[CmdletBinding()]
param(
    [string]$SiteUrl = 'http://win-0hcos5to4j1/sites/ArchTest01',
    [string]$FolderUrl = '/sites/ArchTest01/Shared Documents',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\sp-folder-list.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}
try { Add-PSSnapin Microsoft.SharePoint.PowerShell -ErrorAction SilentlyContinue } catch { }
$site = New-Object Microsoft.SharePoint.SPSite($SiteUrl)
try {
    $web = $site.OpenWeb()
    try {
        $folder = $web.GetFolder($FolderUrl)
        if (-not $folder.Exists) { W "文件夹不存在：$FolderUrl"; }
        else {
            W ("文件夹 {0} 共 {1} 个文件" -f $FolderUrl, $folder.Files.Count)
            foreach ($f in $folder.Files) {
                W ("  {0,-45} {1,10}  {2}" -f $f.Name, $f.Length, $f.TimeLastModified.ToString('yyyy-MM-dd HH:mm:ss'))
            }
            foreach ($sf in $folder.SubFolders) {
                W ("  [子文件夹] {0}" -f $sf.Name)
                foreach ($f in $sf.Files) { W ("    {0,-43} {1,10}  {2}" -f $f.Name, $f.Length, $f.TimeLastModified.ToString('yyyy-MM-dd HH:mm:ss')) }
            }
        }
    } finally { $web.Dispose() }
} finally { $site.Dispose() }
W "list-spfolder-done"
