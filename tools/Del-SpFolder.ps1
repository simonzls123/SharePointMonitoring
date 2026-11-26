<#
.SYNOPSIS
删除 SharePoint 文档库下的测试文件夹（SOM 方式，含占位/普通文件），用于清理往返演练的残留。

.EXAMPLE
.\Del-SpFolder.ps1 -FolderRel "/sites/ArchTest01/Shared Documents/acc-real,/sites/ArchTest01/Shared Documents/acc-real2"
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$FolderRel,
    [string]$SiteUrl = 'http://win-0hcos5to4j1/sites/ArchTest01',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\del-sp-folder.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    Write-Host $m
    try { Add-Content -LiteralPath $LogPath -Value ("[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m) -Encoding UTF8 } catch { }
}
try { Set-Content -LiteralPath $LogPath -Value ("# del sp folder " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8 } catch { }
Add-PSSnapin Microsoft.SharePoint.PowerShell -ErrorAction SilentlyContinue
$site = New-Object Microsoft.SharePoint.SPSite($SiteUrl)
try {
    $web = $site.OpenWeb()
    try {
        foreach ($rel in ($FolderRel -split ',')) {
            $r = $rel.Trim()
            if ([string]::IsNullOrWhiteSpace($r)) { continue }
            $f = $web.GetFolder($r)
            if (-not $f.Exists) { W ('跳过（不存在）：' + $r); continue }
            W ('删除文件 {0} 个：{1}' -f $f.Files.Count, $r)
            try { $f.Delete(); W ('  已删除：' + $r) } catch { W ('  删除失败：' + $_.Exception.Message) }
        }
        $web.Update()
    } finally { $web.Dispose() }
} finally { $site.Dispose() }
W 'del-sp-folder-done'
