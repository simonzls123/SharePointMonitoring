<#
.SYNOPSIS
在**本机**用真实 Office（Word COM）打开 WebDAV 上的归档文件，验证"WebDAV 双击 → Office 打开"这条路。

.DESCRIPTION
两条路径都测：
  A) 映射盘路径  Z:\dp-demo\功能介绍.docx            —— 等价于资源管理器里双击（走 Windows WebDAV 重定向器）
  B) http URL    http://192.0.2.3/sites/.../功能介绍.docx —— Office 自己的 WebDAV 栈（Word 直接开 URL）

输出：是否打开成功、是否只读、页数、前 80 个字符（证明是真实内容而不是占位文本）。
用法：pwsh -File tools/Test-WebDavOfficeOpen.ps1
#>
[CmdletBinding()]
param(
    [string]$DavPath = 'Z:\dp-demo\功能介绍.docx',
    [string]$HttpUrl = 'http://192.0.2.3/sites/ArchTest01/Shared Documents/dp-demo/功能介绍.docx',
    [ValidateSet('both', 'dav', 'http')][string]$Only = 'both',
    [int]$TimeoutSeconds = 90
)
$ErrorActionPreference = 'Continue'

function Test-One([string]$label, [string]$target) {
    Write-Output ("===== {0} =====" -f $label)
    Write-Output ("  目标: {0}" -f $target)
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $word = $null
    try {
        $word = New-Object -ComObject Word.Application
        $word.Visible = $false
        $word.DisplayAlerts = 0
        # Open(FileName, ConfirmConversions, ReadOnly, AddToRecentFiles)
        $doc = $word.Documents.Open($target, $false, $true, $false)
        $sw.Stop()
        $text = ''
        try { $text = $doc.Range(0, [Math]::Min(80, $doc.Characters.Count)).Text } catch { }
        Write-Output ("  ✔ 打开成功，用时 {0:N1}s" -f $sw.Elapsed.TotalSeconds)
        Write-Output ("    文件名    = {0}" -f $doc.Name)
        Write-Output ("    只读      = {0}" -f $doc.ReadOnly)
        Write-Output ("    页数      = {0}" -f $doc.ComputeStatistics(2))
        Write-Output ("    字符数    = {0}" -f $doc.Characters.Count)
        Write-Output ("    正文前80字= {0}" -f ($text -replace "`r|`n", ' '))
        $doc.Close($false)
    } catch {
        $sw.Stop()
        Write-Output ("  ✘ 打开失败，用时 {0:N1}s：{1}" -f $sw.Elapsed.TotalSeconds, $_.Exception.Message)
    } finally {
        if ($word) { try { $word.Quit() } catch { } ; try { [void][System.Runtime.InteropServices.Marshal]::ReleaseComObject($word) } catch { } }
        Get-Process WINWORD -ErrorAction SilentlyContinue | Where-Object { $_.MainWindowTitle -eq '' } | ForEach-Object { try { $_.Kill() } catch { } }
    }
}

if ($Only -ne 'http') { Test-One 'A) 映射盘路径（资源管理器双击等价路径）' $DavPath }
if ($Only -ne 'dav') { Test-One 'B) http URL（Office 自带 WebDAV 客户端）' $HttpUrl }
Write-Output 'webdav-office-test-done'
