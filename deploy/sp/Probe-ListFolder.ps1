<# .SYNOPSIS 列出文档库某文件夹里的文件（名称/大小/修改时间），用于核对还原/归档/改名结果。 #>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$SiteUrl,
    [Parameter(Mandatory = $true)][string]$FolderRel,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\probe-list.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# 列目录 " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8
Add-PSSnapin Microsoft.SharePoint.PowerShell -ErrorAction SilentlyContinue
try {
    $site = New-Object Microsoft.SharePoint.SPSite($SiteUrl)
    try {
        $web = $site.OpenWeb()
        try {
            $folder = $web.GetFolder($FolderRel)
            if (-not $folder.Exists) { W '!! 文件夹不存在'; W 'probe-list-done'; return }
            W ("目录 " + $FolderRel + "（" + $folder.Files.Count + " 个文件）")
            foreach ($f in ($folder.Files | Sort-Object Name)) {
                W ("  {0,-46} {1,12:n0}B {2:yyyy-MM-dd HH:mm}" -f $f.Name, $f.Length, $f.TimeLastModified)
            }
        } finally { $web.Dispose() }
    } finally { $site.Dispose() }
} catch { W ('!!! 异常: ' + $_.Exception.Message) }
W 'probe-list-done'
