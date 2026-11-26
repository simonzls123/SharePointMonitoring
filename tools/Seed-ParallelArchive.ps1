<#
.SYNOPSIS
造"多服务器并行归档 + 跨农场去重"测试数据：每个农场各建 N 个独有文件 + M 个**跨农场内容相同**的文件。

.DESCRIPTION
用途：
  · 并行归档压测——两台农场各自多 worker 同时领取任务，观察并发度、吞吐与是否互相干扰；
  · 跨农场去重——两个农场各放一份**内容完全相同**的文件，第二份应变成 .ref 引用（is_deduplicated=1），
    而**去重项的还原**正是 2026-09-23 修过的那条水合路径（canonical 在别的根/别的农场），必须真机复验；
  · 修改时间回填到过去，避免被 Agent 的"近 7 天修改保护"直接跳过。

实现要点（踩过的坑）：
  · 独有文件用**每台机器不同的种子**生成 → 各农场内容不同；
  · 相同文件用**固定种子 + 同样的序号**生成 → 两台机器算出来字节完全一致（用 SHA 校验）；
  · 文件必须建在**文档库**内的文件夹里，否则 SPFile.Item 为 null、修改时间回填不上。

.EXAMPLE
.\tools\Run-OnSharePoint.ps1 -ScriptPath tools\Seed-ParallelArchive.ps1 `
  -ScriptArguments '-SiteUrl http://win-0hcos5to4j1/sites/ArchTest01 -LibraryRel "/sites/ArchTest01/Shared Documents" -FolderName par-r1 -UniqueSeed 20260923 -UniqueCount 12 -SameCount 3' `
  -RemoteHost WIN-0HCOS5TO4J1 -LogFile C:\SharePointMonitoring\tools\seed-par.log -LogDoneMarker seed-par-done
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$SiteUrl,
    [Parameter(Mandatory = $true)][string]$LibraryRel,
    [Parameter(Mandatory = $true)][string]$FolderName,
    [int]$UniqueSeed = 1,
    [int]$UniqueCount = 12,
    [int]$SameCount = 3,
    [int]$FileKb = 2048,
    [int]$BackdateDays = 400,
    # 相同文件的固定种子：两台机器必须传**同一个值**，生成出来的字节才会一致
    [int]$SameContentSeed = 777,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\seed-par.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# 并行/去重造数 " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8
function Get-Sha256([byte[]]$bytes) {
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try { return ([BitConverter]::ToString($sha.ComputeHash($bytes)) -replace '-', '').ToLowerInvariant() } finally { $sha.Dispose() }
}

$folderRel = ($LibraryRel.TrimEnd('/') + '/' + $FolderName)
$rows = @()
try {
    Add-PSSnapin Microsoft.SharePoint.PowerShell -ErrorAction SilentlyContinue
    $site = New-Object Microsoft.SharePoint.SPSite($SiteUrl)
    try {
        $web = $site.OpenWeb()
        try {
            W ("站点=" + $web.Url + "  目标=" + $folderRel)
            $folder = $web.GetFolder($folderRel)
            if (-not $folder.Exists) { [void]$web.Folders.Add($folderRel); W '  已新建文件夹' }

            function Add-One([string]$name, [byte[]]$bytes) {
                [void]$web.Files.Add("$folderRel/$name", $bytes, $true)
                $f = $web.GetFile("$folderRel/$name")
                if ($null -eq $f.Item) { W ("  !! {0} 不在文档库内，时间回填不了" -f $name); return }
                $f.Item['Modified'] = (Get-Date).AddDays(-$BackdateDays)
                $f.Item['Created'] = (Get-Date).AddDays(-$BackdateDays - 200)
                $f.Item.Update()
                $mod = $web.GetFile("$folderRel/$name").Item['Modified'].ToString('yyyy-MM-dd')
                $sha = Get-Sha256 $bytes
                W ("  {0,-26} {1,10:n0}B 修改={2} sha={3}" -f $name, $bytes.Length, $mod, $sha.Substring(0, 16))
                $script:rows += [pscustomobject]@{ name = $name; bytes = $bytes.Length; sha256 = $sha; kind = $(if ($name -like 'same-*') { 'same' } else { 'unique' }) }
            }

            W ''
            W ("== 1. 独有文件 {0} 个（种子 {1}，各机器内容不同）==" -f $UniqueCount, $UniqueSeed)
            $rnd = New-Object Random $UniqueSeed
            for ($i = 1; $i -le $UniqueCount; $i++) {
                $bytes = New-Object byte[] ($FileKb * 1024)
                $rnd.NextBytes($bytes)
                Add-One ("uniq-{0:d2}.bin" -f $i) $bytes
            }

            W ''
            W ("== 2. 跨农场相同文件 {0} 个（固定种子 {1}，两台机器字节一致）==" -f $SameCount, $SameContentSeed)
            for ($i = 1; $i -le $SameCount; $i++) {
                $rnd2 = New-Object Random ($SameContentSeed + $i)   # 与机器/顺序无关 → 跨农场一致
                $bytes = New-Object byte[] ($FileKb * 1024)
                $rnd2.NextBytes($bytes)
                Add-One ("same-{0:d2}.bin" -f $i) $bytes
            }

            W ''
            W ("SUMMARY_JSON=" + ($rows | ConvertTo-Json -Compress))
            W ("  文件数=" + $rows.Count + "  总字节=" + (($rows | Measure-Object -Property bytes -Sum).Sum))
        } finally { $web.Dispose() }
    } finally { $site.Dispose() }
} catch { W ('!!! 异常: ' + $_.Exception.Message) }
W 'seed-par-done'
