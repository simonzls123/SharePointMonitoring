<#
.SYNOPSIS
看本机磁盘余量与指定目录下的"部署残留"占用（备份/失败目录），供人工决定是否清理。
#>
[CmdletBinding()]
param(
    [string]$Root = 'C:\SharePointMonitoring',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\diag-disk-leftovers.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# 磁盘与残留 " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8

W "== 磁盘 =="
Get-CimInstance Win32_LogicalDisk -Filter 'DriveType=3' | ForEach-Object {
    W ("  {0} 总 {1:N1} GB 可用 {2:N1} GB ({3:N0}%)" -f $_.DeviceID, ($_.Size / 1GB), ($_.FreeSpace / 1GB), (100 * $_.FreeSpace / $_.Size))
}

W ""
W ("== {0} 下的备份/残留目录 ==" -f $Root)
Get-ChildItem -LiteralPath $Root -Directory -ErrorAction SilentlyContinue |
    Where-Object { $_.Name -match '\.bak-|\.failed-|^stage|Stage$|New$' } |
    Sort-Object Name | ForEach-Object {
        $s = (Get-ChildItem -LiteralPath $_.FullName -Recurse -File -ErrorAction SilentlyContinue | Measure-Object Length -Sum).Sum
        W ("  {0,-46} {1,8:N1} MB   最后写入 {2:yyyy-MM-dd HH:mm}" -f $_.Name, ($s / 1MB), $_.LastWriteTime)
    }
W "diag-disk-leftovers-done"
