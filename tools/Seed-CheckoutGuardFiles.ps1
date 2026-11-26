<#
.SYNOPSIS
造"签出/锁定"守护测试数据：在文档库内建 3 个回填过日期的文件，其中 1 个签出、1 个锁定，另 1 个正常。

.DESCRIPTION
验证 PRD 里的数据安全规则：**已签出 / 被锁定（以及记录、法务保全、IRM、有待办工作流）的文件不得被归档**。
归档后的下一步是"删源换占位"，所以这条守护一旦失效就是"把别人正在编辑的文件搬走"的数据事故。

动作：
  seed    —— 建文件夹 + 3 个文件（修改时间回填 400 天）→ 打印状态
  status  —— 只打印 3 个文件的签出/锁定状态
  checkin —— 取消签出、解除锁定（用于验证"解除后下一次扫描就会归档"）

.EXAMPLE
.\tools\Run-OnSharePoint.ps1 -ScriptPath tools\Seed-CheckoutGuardFiles.ps1 `
  -ScriptArguments '-Action seed -SiteUrl http://192.0.2.4/sites/CodexArchive -LibraryRel "/sites/CodexArchive/Shared Documents" -FolderName guard-r1' `
  -RemoteHost WIN-BTK47LMFDFJ -LogFile C:\SharePointMonitoring\tools\seed-guard.log -LogDoneMarker guard-done
#>
[CmdletBinding()]
param(
    [ValidateSet('seed', 'status', 'checkin')][string]$Action = 'seed',
    [string]$SiteUrl = 'http://192.0.2.4/sites/CodexArchive',
    [string]$LibraryRel = '/sites/CodexArchive/Shared Documents',
    [string]$FolderName = 'guard-r1',
    [int]$BackdateDays = 400,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\seed-guard.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# 签出/锁定守护 " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME + " action=" + $Action) -Encoding UTF8
Add-PSSnapin Microsoft.SharePoint.PowerShell -ErrorAction SilentlyContinue

$folderRel = ($LibraryRel.TrimEnd('/') + '/' + $FolderName)
$names = @('guard-checkedout.docx', 'guard-locked.docx', 'guard-normal.docx')

try {
    $site = New-Object Microsoft.SharePoint.SPSite($SiteUrl)
    try {
        $web = $site.OpenWeb()
        try {
            if ($Action -eq 'seed') {
                $folder = $web.GetFolder($folderRel)
                if (-not $folder.Exists) { [void]$web.Folders.Add($folderRel); W ('  已建文件夹 ' + $folderRel) }
                foreach ($n in $names) {
                    $bytes = New-Object byte[] (256 * 1024)
                    (New-Object Random ($n.GetHashCode() -band 0x7fffffff)).NextBytes($bytes)
                    [void]$web.Files.Add("$folderRel/$n", $bytes, $true)
                    $f = $web.GetFile("$folderRel/$n")
                    if ($f.Item) { $f.Item['Modified'] = (Get-Date).AddDays(-$BackdateDays); $f.Item.Update() }
                    W ("  建文件 {0}（{1:n0}B，修改回填 {2} 天）" -f $n, $bytes.Length, $BackdateDays)
                }
                # 签出第一个、锁定第二个
                $co = $web.GetFile("$folderRel/guard-checkedout.docx")
                if ($co.CheckOutType -eq [Microsoft.SharePoint.SPFile+SPCheckOutType]::None) { $co.CheckOut() }
                W ("  guard-checkedout.docx 已签出：CheckOutType=" + $web.GetFile("$folderRel/guard-checkedout.docx").CheckOutType)
                $lk = $web.GetFile("$folderRel/guard-locked.docx")
                # Lock 的签名是 (SPLockType, string lockId, TimeSpan timeout) —— 反射确认过的三个参数
                if ($lk.LockType -eq [Microsoft.SharePoint.SPFile+SPLockType]::None) {
                    $lk.Lock([Microsoft.SharePoint.SPFile+SPLockType]::Exclusive, 'codex-guard-test', [TimeSpan]::FromMinutes(30))
                }
                W ("  guard-locked.docx 已加排他锁：LockType=" + $web.GetFile("$folderRel/guard-locked.docx").LockType)
            }

            if ($Action -eq 'checkin') {
                $co = $web.GetFile("$folderRel/guard-checkedout.docx")
                if ($co.CheckOutType -ne [Microsoft.SharePoint.SPFile+SPCheckOutType]::None) { $co.UndoCheckOut() }
                $lk = $web.GetFile("$folderRel/guard-locked.docx")
                # SPFile 上没有 Unlock()：解除排他锁用 ReleaseLock(lockId)（反射确认：
                # Lock(SPLockType,String,TimeSpan) / RefreshLock / ReleaseLock / ConvertLock）
                if ($lk.LockType -ne [Microsoft.SharePoint.SPFile+SPLockType]::None) { $lk.ReleaseLock($lk.LockId) }
                W '  已取消签出并解锁'
            }

            W ''
            W '== 当前状态 =='
            foreach ($n in $names) {
                $f = $web.GetFile("$folderRel/$n")
                if (-not $f.Exists) { W ("  {0,-26} 不存在" -f $n); continue }
                $mod = if ($f.Item) { $f.Item['Modified'].ToString('yyyy-MM-dd') } else { '?' }
                W ("  {0,-26} {1,10:n0}B CheckOut={2,-8} Lock={3,-10} 修改={4}" -f $n, $f.Length, $f.CheckOutType, $f.LockType, $mod)
            }
        } finally { $web.Dispose() }
    } finally { $site.Dispose() }
} catch { W ('!!! 异常: ' + $_.Exception.Message) }
W 'guard-done'
