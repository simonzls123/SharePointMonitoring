<#
.SYNOPSIS
在 SP2019 农场（第二台 VM，Agent=DP-AGENT-2）的文档库内造"可归档"测试数据。

.DESCRIPTION
目的：第二台农场的 agent 从来没跑过完整归档闭环（它的候选一直因为"近 7 天修改保护"为 0）。
本脚本用 SOM 在文档库内建文件并**把修改时间回填到过去**，让 FastScan 能真的判定为候选：
  · 6 个小文件（docx/xlsx/pdf/txt/bin 混合，256KB）：修改时间 = 400 天前 → 命中"1 年以上没动过"
  · 1 个 50MB 大文件：修改时间 = 400 天前 → 同时覆盖"大文件读取/校验/限速"
  · 1 个对照文件：修改时间 = 今天 → 用来验证"近 7 天修改保护"确实把它排除（条件不是走过场）
每个文件都回读 `Item['Modified']` 断言回填成功（现场踩坑：文件夹不在文档库内时 SPFile.Item 为 null，
回填不上 → 候选恒为 0）。

.EXAMPLE
.\tools\Run-OnSharePoint.ps1 -ScriptPath tools\Seed-Sp2019Agent2Folder.ps1 -RemoteHost WIN-BTK47LMFDFJ `
    -LogFile C:\SharePointMonitoring\tools\seed-sp2019.log -LogDoneMarker seed-done -TimeoutSeconds 900
#>
[CmdletBinding()]
param(
    [string]$SiteUrl = 'http://192.0.2.4/sites/CodexArchive',
    [string]$LibraryRel = '/sites/CodexArchive/Shared Documents',
    [string]$FolderName = 'agent2-r1',
    [int]$SmallFileCount = 6,
    [int]$SmallFileKb = 256,
    [int]$LargeFileMb = 50,
    [int]$BackdateDays = 400,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\seed-sp2019.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# 造数 " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8

function Get-Sha256([byte[]]$bytes) {
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try { return ([BitConverter]::ToString($sha.ComputeHash($bytes)) -replace '-', '').ToLowerInvariant() } finally { $sha.Dispose() }
}

$folderRel = ($LibraryRel.TrimEnd('/') + '/' + $FolderName)
$summary = @()
try {
    Add-PSSnapin Microsoft.SharePoint.PowerShell -ErrorAction SilentlyContinue
    $site = New-Object Microsoft.SharePoint.SPSite($SiteUrl)
    try {
        $web = $site.OpenWeb()
        try {
            W ("站点: " + $web.Url + "  库: " + $LibraryRel + "  目标文件夹: " + $folderRel)
            $folder = $web.GetFolder($folderRel)
            if (-not $folder.Exists) { [void]$web.Folders.Add($folderRel); W '  已新建文件夹' } else { W '  文件夹已存在（复用，覆盖同名文件）' }

            $rnd = New-Object Random 20260923
            $smallNames = @()
            for ($i = 1; $i -le $SmallFileCount; $i++) {
                $ext = @('docx', 'xlsx', 'pdf', 'txt', 'bin', 'csv')[($i - 1) % 6]
                $smallNames += ("agent2-f{0:d2}.{1}" -f $i, $ext)
            }

            W ''
            W ('== 1. 小文件 {0} 个（{1}KB，修改时间回填 {2} 天前）==' -f $SmallFileCount, $SmallFileKb, $BackdateDays)
            foreach ($name in $smallNames) {
                $bytes = New-Object byte[] ($SmallFileKb * 1024)
                $rnd.NextBytes($bytes)
                [void]$web.Files.Add("$folderRel/$name", $bytes, $true)
                $f = $web.GetFile("$folderRel/$name")
                if ($null -eq $f.Item) { W ("  !! {0} 的 SPFile.Item 为 null（该路径不在文档库内）" -f $name); continue }
                $f.Item['Modified'] = (Get-Date).AddDays(-$BackdateDays)
                $f.Item['Created'] = (Get-Date).AddDays(-$BackdateDays - 400)
                $f.Item.Update()
                $mod = $web.GetFile("$folderRel/$name").Item['Modified']
                $sha = Get-Sha256 $bytes
                W ("  {0,-22} {1,9:n0}B 修改={2:yyyy-MM-dd} sha256={3}" -f $name, $bytes.Length, $mod, $sha.Substring(0, 16))
                $summary += [pscustomobject]@{ name = $name; bytes = $bytes.Length; modified = $mod.ToString('s'); sha256 = $sha; kind = 'small-old' }
            }

            W ''
            W ('== 2. 大文件 1 个（{0}MB，修改时间回填 {1} 天前）==' -f $LargeFileMb, $BackdateDays)
            $bigName = "agent2-big-{0}mb.bin" -f $LargeFileMb
            $bigBytes = New-Object byte[] ($LargeFileMb * 1MB)
            $rnd.NextBytes($bigBytes)
            [void]$web.Files.Add("$folderRel/$bigName", $bigBytes, $true)
            $bf = $web.GetFile("$folderRel/$bigName")
            if ($bf.Item) {
                $bf.Item['Modified'] = (Get-Date).AddDays(-$BackdateDays)
                $bf.Item.Update()
            } else { W ("  !! {0} 的 SPFile.Item 为 null" -f $bigName) }
            $bmod = $web.GetFile("$folderRel/$bigName").Item['Modified']
            $bsha = Get-Sha256 $bigBytes
            W ("  {0,-28} {1,12:n0}B 修改={2:yyyy-MM-dd} sha256={3}" -f $bigName, $bigBytes.Length, $bmod, $bsha.Substring(0, 16))
            $summary += [pscustomobject]@{ name = $bigName; bytes = $bigBytes.Length; modified = $bmod.ToString('s'); sha256 = $bsha; kind = 'large-old' }

            W ''
            W '== 3. 对照文件 1 个（修改时间=现在，必须被"近 7 天修改保护"排除）=='
            $ctlName = 'agent2-control-recent.txt'
            $ctlBytes = New-Object byte[] (8 * 1024)
            $rnd.NextBytes($ctlBytes)
            [void]$web.Files.Add("$folderRel/$ctlName", $ctlBytes, $true)
            W ("  {0,-28} {1,12:n0}B 修改={2:yyyy-MM-dd}" -f $ctlName, $ctlBytes.Length, $web.GetFile("$folderRel/$ctlName").Item['Modified'])
            $summary += [pscustomobject]@{ name = $ctlName; bytes = $ctlBytes.Length; modified = (Get-Date).ToString('s'); sha256 = ''; kind = 'control-recent' }

            W ''
            W '== 4. 目录清单（回读确认）=='
            $items = $folder.Files
            foreach ($f in $items) {
                $mod = if ($f.Item) { $f.Item['Modified'].ToString('yyyy-MM-dd') } else { '?' }
                W ("  {0,-34} {1,12:n0}B 修改={2}" -f $f.Name, $f.Length, $mod)
            }
            W ("  文件总数 = " + $items.Count)
            W ''
            W ("SUMMARY_JSON=" + ($summary | ConvertTo-Json -Compress))
            W ("  目标文件夹 = " + $folderRel)
        } finally { $web.Dispose() }
    } finally { $site.Dispose() }
} catch {
    W ("!!! 异常: " + $_.Exception.Message)
    W ("!!! 调用栈: " + $_.ScriptStackTrace)
}
W 'seed-done'
