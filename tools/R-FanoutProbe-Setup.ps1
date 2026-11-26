<#
.SYNOPSIS
并发归档演练造数：在同一目录建 N 个较大文件（默认 3×40MB），用于验证"多线程并行归档 + 单任务吞吐"。

.DESCRIPTION
用户要求："多台服务器能实现多线程快速执行"、"高效"。本脚本配合策略（整目录自动归档）触发多任务，
随后观察 Agent 的 WorkerSlots（2 槽）是否真的并行、以及每个 job 的 bytes_per_second。
文件内容是随机字节（不可压缩，避免被文件系统压缩干扰吞吐测量），修改时间回填 30 天前避开"近 7 天修改保护"。

注意：参数里不能有空格（计划任务包装脚本按空格拆参数）。
#>
[CmdletBinding()]
param(
    [string]$SiteUrl = 'http://win-0hcos5to4j1/sites/ArchTest01',
    [string]$LibraryRel = '/sites/ArchTest01/Shared Documents',
    [string]$FolderName = 'fanout-r1',
    [int]$FileCount = 3,
    [int]$SizeMb = 40,
    # 随机种子：默认按时间取，**必须每个用例不同**——同种子+同尺寸会生成完全相同的字节，
    # 归档时被去重（is_deduplicated=true）跳过复制，吞吐/限速测量就失真了（现场踩过）。
    [int]$Seed = 0,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\r-fanout-probe.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    Write-Host $m
    try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { }
}
try { Set-Content -LiteralPath $LogPath -Value ("# fanout probe setup " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8 } catch { }

$site = $null; $web = $null
try {
    Add-PSSnapin Microsoft.SharePoint.PowerShell -ErrorAction SilentlyContinue
    $site = New-Object Microsoft.SharePoint.SPSite($SiteUrl)
    $web = $site.OpenWeb()
    $folderRel = ($LibraryRel.TrimEnd('/') + '/' + $FolderName)
    $folder = $web.GetFolder($folderRel)
    if (-not $folder.Exists) { [void]$web.Folders.Add($folderRel) }
    if ($Seed -le 0) { $Seed = [int]((Get-Date).ToUniversalTime() - [datetime]'2026-01-01').TotalSeconds }
    W ('随机种子 = ' + $Seed)
    $rnd = New-Object Random $Seed
    for ($i = 1; $i -le $FileCount; $i++) {
        $name = ('fanout-{0:d2}.bin' -f $i)
        $bytes = New-Object byte[] ($SizeMb * 1024 * 1024)
        $rnd.NextBytes($bytes)
        $sw = [Diagnostics.Stopwatch]::StartNew()
        [void]$web.Files.Add("$folderRel/$name", $bytes, $true)
        $sw.Stop()
        $f = $web.GetFile("$folderRel/$name")
        if ($null -ne $f.Item) { $f.Item['Modified'] = (Get-Date).AddDays(-30); $f.Item.Update() }
        W ('已建 {0}（{1} MB，上传耗时 {2:N1}s）' -f "$folderRel/$name", $SizeMb, $sw.Elapsed.TotalSeconds)
    }
    W ('FOLDER_REL=' + $folderRel)
    W ('文件数=' + $FileCount + '，单个=' + $SizeMb + ' MB，合计=' + ($FileCount * $SizeMb) + ' MB')
} catch {
    W ('异常：' + $_.Exception.Message)
    W ('  行 ' + $_.InvocationInfo.ScriptLineNumber)
} finally {
    if ($web) { try { $web.Dispose() } catch { } }
    if ($site) { try { $site.Dispose() } catch { } }
}
W 'r-fanout-probe-done'
