<#
.SYNOPSIS
修复被误写的"归档占位"文件（A14 演练中 WebDAV 写入未被拦截导致的现场残留）。

.DESCRIPTION
用 SharePoint 对象模型（SOM）按产品格式重写占位内容（MagicHeader + 元数据，OpenUrl 指向中心 API），
并删除演练遗留的临时文件。SOM 走服务器端对象模型，不受 WFE HttpModule 影响，因此不论模块状态如何都能修复。

.NOTES
现场事故：模块指向的中心（5001）停服 + FailOpen=true → WebDAV 读到占位内容且 PUT 成功覆盖，
故需把该文件恢复成产品格式的占位。
#>
[CmdletBinding()]
param(
    [string]$SiteUrl = 'http://win-0hcos5to4j1/sites/ArchTest01',
    [string]$FileUrl = '/sites/ArchTest01/Shared Documents/arch-big-ArchTest01.bin',
    [string]$ArchiveId = 'ARC-20260919-ONLINEOK01',
    [string]$FileName = 'arch-big-ArchTest01.bin',
    [long]$OriginalSize = 1044,
    [string]$Sha256 = '353984cfcd2c5579a21667872e3f0a9c3d78c635024e44c49cd3ddfbd5587775',
    [string]$ArchivedAtUtc = '2026-09-18T10:21:56Z',
    [string]$OpenUrl = 'http://192.0.2.3:5000/api/archive/open/ARC-20260919-ONLINEOK01/arch-big-ArchTest01.bin',
    [string]$RestoreUrl = 'http://192.0.2.3:5000/#/archive-restore',
    [string[]]$DeleteUrls = @('/sites/ArchTest01/Shared Documents/a14-write-test.txt'),
    # 说明：经计划任务投送时参数用空格分隔，含空格的路径会被拆开，因此提供"FolderUrl(URL 编码) + 叶子名"的写法
    [string]$FolderUrl = '/sites/ArchTest01/Shared%20Documents',
    [string[]]$DeleteLeafNames = @(),
    [string]$LogPath = 'C:\SharePointMonitoring\tools\repair-placeholder.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}
try { Add-PSSnapin Microsoft.SharePoint.PowerShell -ErrorAction SilentlyContinue } catch { }

$txt = @(
    '[SPS-ARCHIVED-V1]'
    "ArchiveId=$ArchiveId"
    "FileName=$FileName"
    "OriginalSize=$OriginalSize"
    "Sha256=$Sha256"
    "ArchivedAtUtc=$ArchivedAtUtc"
    'Mode=ReadOnlyProxy'
    "OpenUrl=$OpenUrl"
    "RestoreUrl=$RestoreUrl"
    'Note=该文档已归档。在线打开为只读；如需编辑请先还原。'
) -join "`r`n"
$txt += "`r`n"
$bytes = [Text.Encoding]::UTF8.GetBytes($txt)
W ("占位内容 {0} 字节，魔术头 {1}" -f $bytes.Length, '[SPS-ARCHIVED-V1]')

$site = New-Object Microsoft.SharePoint.SPSite($SiteUrl)
try {
    $web = $site.OpenWeb()
    try {
        $f = $web.GetFile($FileUrl)
        W ("写入前：Exists={0} Length={1}" -f $f.Exists, $(if ($f.Exists) { $f.Length } else { -1 }))
        [void]$web.Files.Add($FileUrl, $bytes, $true)
        $f2 = $web.GetFile($FileUrl)
        $f2.Update()
        W ("写入后：Exists={0} Length={1} Modified={2}" -f $f2.Exists, $f2.Length, $f2.TimeLastModified)

        foreach ($u in $DeleteUrls) {
            $tmp = $web.GetFile($u)
            if ($tmp.Exists) {
                $tmp.Delete()
                W ("已删除演练遗留文件：{0}" -f $u)
            } else { W ("无需删除（不存在）：{0}" -f $u) }
        }
        if ($DeleteLeafNames.Count -gt 0) {
            $folder = [uri]::UnescapeDataString($FolderUrl)
            foreach ($leaf in $DeleteLeafNames) {
                $u = ($folder.TrimEnd('/') + '/' + $leaf)
                $tmp = $web.GetFile($u)
                if ($tmp.Exists) { $tmp.Delete(); W ("已删除：{0}" -f $u) } else { W ("无需删除（不存在）：{0}" -f $u) }
            }
        }
    } finally { $web.Dispose() }
} finally { $site.Dispose() }
W "repair-placeholder-done"
