<#
.SYNOPSIS
在多服务器归档场景下准备**共享归档存储**（SMB 共享），并打印中心应用池身份用于权限核对。

.DESCRIPTION
现场实测（2026-09-22）：中心存储根配的是本机路径 C:\SharePointMonitoring\Archive，
192.0.2.1 上的归档 Agent 就写到了它自己的 C 盘 —— 中心打开/预览直接报"归档文件不存在"(404)。
多台 Agent 并行归档必须让所有 Agent 与中心看到**同一份**存储：
  本脚本在中心服务器上建目录 + 建共享，供 Agent 用 UNC 路径写入。
生产建议用专用文件服务器 / DFS / 对象存储，本脚本只解决"同机共享"这一最小可用形态。

.EXAMPLE
.\Run-OnSharePoint.ps1 -ScriptPath .\tools\Prep-SharedArchiveStore.ps1 -LogFile C:\SharePointMonitoring\tools\prep-shared-store.log -LogDoneMarker prep-shared-store-done
#>
[CmdletBinding()]
param(
    [string]$Path = 'C:\SharePointMonitoring\ArchiveStore',
    [string]$ShareName = 'ArchiveStore',
    [string]$FullAccessAccount = 'CONTOSO\svc-monitoring',
    [string]$ReadAccessAccount = 'INSIGHT\Domain Users',
    [string]$PoolName = 'MonitoringCenterPool',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\prep-shared-store.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# 准备共享归档存储 " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8

W "== 1. 目录 =="
New-Item -ItemType Directory -Path $Path -Force | Out-Null
W ("  目录: {0}  存在={1}" -f $Path, (Test-Path -LiteralPath $Path))

W ""
W "== 2. SMB 共享 =="
$existing = Get-SmbShare -Name $ShareName -ErrorAction SilentlyContinue
if ($existing) { W ("  共享已存在: " + $existing.Path) }
else {
    try {
        New-SmbShare -Name $ShareName -Path $Path -FullAccess $FullAccessAccount -ReadAccess $ReadAccessAccount -ErrorAction Stop | Out-Null
        W ("  已创建共享 \\{0}\{1} -> {2}（完全控制={3}，只读={4}）" -f $env:COMPUTERNAME, $ShareName, $Path, $FullAccessAccount, $ReadAccessAccount)
    } catch { W ("  创建失败: " + $_.Exception.Message) }
}
Get-SmbShare -Name $ShareName -ErrorAction SilentlyContinue | ForEach-Object { W ("  " + $_.Name + "  " + $_.Path) }
Get-SmbShareAccess -Name $ShareName -ErrorAction SilentlyContinue | ForEach-Object { W ("  授权: {0} {1}" -f $_.AccountName, $_.AccessRight) }

W ""
W "== 3. 中心应用池身份（它必须有共享读写权限）=="
try {
    Import-Module WebAdministration -ErrorAction Stop
    $id = (Get-ItemProperty ("IIS:\AppPools\" + $PoolName)).processModel
    W ("  {0}: identityType={1} userName={2}" -f $PoolName, $id.identityType, $id.userName)
} catch { W ("  读取失败: " + $_.Exception.Message) }

W ""
W "== 4. 本机走 UNC 写入自检 =="
$probe = Join-Path "\\$env:COMPUTERNAME\$ShareName" ("probe-" + [guid]::NewGuid().ToString('N') + ".txt")
try {
    Set-Content -LiteralPath $probe -Value 'shared-store-probe' -Encoding UTF8
    W ("  写入成功: {0} ({1} bytes)" -f $probe, (Get-Item -LiteralPath $probe).Length)
    Remove-Item -LiteralPath $probe -Force
    W "  清理完成"
} catch { W ("  写入失败: " + $_.Exception.Message) }

W ""
W ("请把中心『归档与还原 → 编辑存储设置』的存储根目录改为：\\{0}\{1}" -f $env:COMPUTERNAME, $ShareName)
W "prep-shared-store-done"
