<#
.SYNOPSIS
把真实 Office 文件（docx/xlsx/pdf 等）上传进指定文档库文件夹，并把修改时间回填到过去。

.DESCRIPTION
为什么需要它：造"随机字节 + Office 扩展名"的文件只能验证"损坏文件降级下载"这条路；
要验证**真预览**（OOXML 渲染 / PDF 渲染），必须上传结构合法的真文件。

用法（配合 Run-OnSharePoint.ps1）：先把文件拷到目标机的某个目录，再跑本脚本上传：
  robocopy <本地> \\<server>\c$\SharePointMonitoring\tools\realfiles /E
  .\tools\Run-OnSharePoint.ps1 -ScriptPath tools\Upload-RealFilesToLib.ps1 `
      -ScriptArguments '-SiteUrl http://192.0.2.4/sites/CodexArchive -FolderRel "/sites/CodexArchive/Shared Documents/agent2-r1" -SourceDir C:\SharePointMonitoring\tools\realfiles -BackdateDays 400' `
      -RemoteHost WIN-BTK47LMFDFJ -LogFile C:\SharePointMonitoring\tools\upload-real.log -LogDoneMarker upload-real-done
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$SiteUrl,
    [Parameter(Mandatory = $true)][string]$FolderRel,
    [Parameter(Mandatory = $true)][string]$SourceDir,
    [int]$BackdateDays = 400,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\upload-real.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# 上传真文件 " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8
function Get-Sha256([byte[]]$bytes) {
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try { return ([BitConverter]::ToString($sha.ComputeHash($bytes)) -replace '-', '').ToLowerInvariant() } finally { $sha.Dispose() }
}

if (-not (Test-Path -LiteralPath $SourceDir)) { W ('!!! 源目录不存在: ' + $SourceDir); W 'upload-real-done'; return }
Add-PSSnapin Microsoft.SharePoint.PowerShell -ErrorAction SilentlyContinue
$summary = @()
try {
    $site = New-Object Microsoft.SharePoint.SPSite($SiteUrl)
    try {
        $web = $site.OpenWeb()
        try {
            $folder = $web.GetFolder($FolderRel)
            if (-not $folder.Exists) { [void]$web.Folders.Add($FolderRel) }
            W ("站点=" + $web.Url + "  目标=" + $FolderRel)
            foreach ($f in (Get-ChildItem -LiteralPath $SourceDir -File | Sort-Object Name)) {
                $sw = [Diagnostics.Stopwatch]::StartNew()
                $bytes = [IO.File]::ReadAllBytes($f.FullName)
                $target = ($FolderRel.TrimEnd('/') + '/' + $f.Name)
                [void]$web.Files.Add($target, $bytes, $true)
                $spFile = $web.GetFile($target)
                if ($null -eq $spFile.Item) {
                    W ("  !! {0} 的 SPFile.Item 为 null（不在文档库内，时间回填不了）" -f $f.Name)
                } else {
                    $spFile.Item['Modified'] = (Get-Date).AddDays(-$BackdateDays)
                    $spFile.Item['Created'] = (Get-Date).AddDays(-$BackdateDays - 200)
                    $spFile.Item.Update()
                }
                $re = $web.GetFile($target)
                $mod = if ($re.Item) { $re.Item['Modified'].ToString('yyyy-MM-dd') } else { '?' }
                $sha = Get-Sha256 $bytes
                # **关键校验**：把 SharePoint 侧的字节回读出来比对 SHA。
                # 现场教训（2026-09-23）：只比"归档中心里的 SHA vs 本地文件 SHA"会把
                # "SP 存的东西 != 我上传的东西"和"归档环节改字节"混在一起，分不清是谁的问题。
                $spSha = ''; $spLen = 0
                try {
                    $spBytes = $re.OpenBinary()
                    $spLen = $spBytes.Length
                    $spSha = Get-Sha256 $spBytes
                } catch { $spSha = 'ERR:' + $_.Exception.Message }
                $verdict = if ($spSha -eq $sha -and $spLen -eq $bytes.Length) { '★SP 字节与源一致' } else { '✘SP 字节与源不一致' }
                W ("  {0,-26} 源={1,11:n0}B SP={2,11:n0}B 修改={3} sha({4}) {5} 用时={6:n1}s" -f $f.Name, $bytes.Length, $spLen, $mod, $sha.Substring(0, 16), $verdict, $sw.Elapsed.TotalSeconds)
                if ($verdict -notlike '*一致*') { W ("      SP sha = " + $spSha) }
                $summary += [pscustomobject]@{ name = $f.Name; bytes = $bytes.Length; spBytes = $spLen; sha256 = $sha; spSha256 = $spSha; modified = $mod }
            }
            W ("SUMMARY_JSON=" + ($summary | ConvertTo-Json -Compress))
        } finally { $web.Dispose() }
    } finally { $site.Dispose() }
} catch { W ('!!! 异常: ' + $_.Exception.Message) }
W 'upload-real-done'
