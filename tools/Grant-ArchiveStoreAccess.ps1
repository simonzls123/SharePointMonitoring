<#
.SYNOPSIS
给中心应用池身份授予共享归档存储的共享级 + NTFS 权限（ApplicationPoolIdentity 不在 Domain Users 里）。

.DESCRIPTION
Prep-SharedArchiveStore.ps1 建共享时给的是 INSIGHT\Domain Users 只读；中心应用池跑的是
`IIS APPPOOL\MonitoringCenterPool` 虚拟账户，既不属于 Domain Users 也没有写权限，
结果中心读不了、也写不了共享根目录。本脚本补上：
  - 共享 ACL：IIS APPPOOL\<池> = Full
  - NTFS ACL：IIS APPPOOL\<池> = Modify（继承到子目录）

.EXAMPLE
.\Grant-ArchiveStoreAccess.ps1 -Path C:\SharePointMonitoring\ArchiveStore -ShareName ArchiveStore -PoolName MonitoringCenterPool
#>
[CmdletBinding()]
param(
    [string]$Path = 'C:\SharePointMonitoring\ArchiveStore',
    [string]$ShareName = 'ArchiveStore',
    [string]$PoolName = 'MonitoringCenterPool',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\grant-archive-store.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# 授予共享存储权限 " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8

$acct = "IIS APPPOOL\$PoolName"
W ("目标账户: " + $acct)

W "== 共享 ACL =="
try {
    Grant-SmbShareAccess -Name $ShareName -AccountName $acct -AccessRight Full -Force -ErrorAction Stop | Out-Null
    W "  已授予 Full"
} catch { W ("  失败: " + $_.Exception.Message) }
Get-SmbShareAccess -Name $ShareName -ErrorAction SilentlyContinue | ForEach-Object { W ("  授权: {0} {1}" -f $_.AccountName, $_.AccessRight) }

W "== NTFS ACL =="
try {
    $acl = Get-Acl -LiteralPath $Path
    $rule = New-Object System.Security.AccessControl.FileSystemAccessRule($acct, 'Modify', 'ContainerInherit,ObjectInherit', 'None', 'Allow')
    $acl.AddAccessRule($rule)
    Set-Acl -LiteralPath $Path -AclObject $acl
    W "  已授予 Modify（继承）"
} catch { W ("  失败: " + $_.Exception.Message) }
(Get-Acl -LiteralPath $Path).Access | Where-Object { $_.IdentityReference -match 'MonitoringCenterPool|administrator|Domain Users' } |
    ForEach-Object { W ("  ACL: {0} {1} {2}" -f $_.IdentityReference, $_.FileSystemRights, $_.AccessControlType) }

W "grant-archive-store-done"
