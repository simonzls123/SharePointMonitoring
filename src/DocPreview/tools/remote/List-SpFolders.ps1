<#
.SYNOPSIS
用 SOM 列出若干 SP 文件夹（核对归档占位是否存在），给"SP/管理中心/WebDAV 三处打开"提供真实路径。
#>
[CmdletBinding()]
param(
    [string]$SiteUrl = 'http://win-0hcos5to4j1/sites/ArchTest01',
    [string[]]$Folders = @(
        '/sites/ArchTest01/Shared Documents/e2e-r13',
        '/sites/ArchTest01/Shared Documents/e2e-r2',
        '/sites/ArchTest01/Shared Documents/agenttest'
    ),
    [string]$LogPath = 'C:\SharePointMonitoring\tools\sp-folders.log'
)
$ErrorActionPreference = 'Continue'
$lines = New-Object System.Collections.Generic.List[string]
function W([string]$m) { $lines.Add($m) | Out-Null; Write-Host $m }

try {
    Add-PSSnapin Microsoft.SharePoint.PowerShell -ErrorAction SilentlyContinue
    $site = Get-SPSite $SiteUrl -ErrorAction Stop
    foreach ($f in $Folders) {
        $web = $site.OpenWeb()
        $folder = $web.GetFolder($f)
        if (-not $folder.Exists) { W "$f ：不存在"; continue }
        $files = $folder.Files
        W ("== $f  共 " + $files.Count + " 个文件 ==")
        foreach ($file in $files) { W ("   " + $file.Name + "  " + $file.Length + "  " + $file.TimeLastModified) }
        foreach ($sub in $folder.SubFolders) { W ("   [子文件夹] " + $sub.Name) }
    }
} catch { W ("!! " + $_.Exception.Message) } finally {
    W 'list-spfolders-done'
    $lines | Set-Content -LiteralPath $LogPath -Encoding UTF8
}
