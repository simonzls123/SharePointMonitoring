<#
.SYNOPSIS
把中心库里所有"指向某个农场所主机"的 URL 一次性改成新主机（VM 改 IP 后用）。

.DESCRIPTION
背景：测试农场是虚拟机，IP 会变（WIN-BTK47LMFDFJ: 192.0.2.1 → 192.0.2.4 → …）。
IP 一变，中心库里**按老地址存起来**的引用全部失效：策略找不到站点集、归档/还原任务打不开
网站集、台账里的"打开/还原"链接指向死地址。

本脚本与 sql\47_repoint_site_url.sql 同类，但：
  · 参数化（-OldHost/-NewHost，可被 Heal-Vms.ps1 调用）；
  · 补上 47 号脚本**漏掉的 site_collection.url / site_collection.host**
    （中心"站点集/网站集"列表就是这张表，漏了它 → 页面按老 IP 打开站点、策略解析失败）；
  · 顺带重指向 archive_scan_item.full_url_norm、doc_access_summary.doc_url_norm；
  · 改前打印各表命中行数、改后复查，便于生产上核对"有变化/无变化"。

只做 REPLACE 前缀替换（`http://old` → `http://new`），不动站点集内部路径。
默认用 archive_center 登录（只读 + DML），改数据必须显式 -WriteConfirm 或 -DryRun。

.EXAMPLE
.\Repoint-Host.ps1 -OldHost 192.0.2.1 -NewHost 192.0.2.4 -DryRun
.\Repoint-Host.ps1 -OldHost 192.0.2.4 -NewHost 192.0.2.9 -WriteConfirm
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$OldHost,
    [Parameter(Mandatory = $true)][string]$NewHost,
    [switch]$WriteConfirm,
    [switch]$DryRun,
    [string]$SqlExecPath = (Join-Path $PSScriptRoot 'Sql-Exec.ps1'),
    [string]$LogPath = (Join-Path (Split-Path -Parent $PSScriptRoot) 'runtime\repoint-host.log')
)
$ErrorActionPreference = 'Stop'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
try { New-Item -ItemType Directory -Force -Path (Split-Path -Parent $LogPath) | Out-Null } catch { }
Set-Content -LiteralPath $LogPath -Value ("# repoint-host " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " " + $OldHost + " -> " + $NewHost) -Encoding UTF8

$oldSchemeHost = 'http://' + $OldHost.TrimEnd('/')
$newSchemeHost = 'http://' + $NewHost.TrimEnd('/')
if ($oldSchemeHost -eq $newSchemeHost) { W 'old = new，无需处理'; W 'repoint-host-done'; return }

# 表.列（URL 前缀替换）；site_collection.host 只有主机名，单独按"等于/以 host 开头"处理
$urlCols = @(
    'archive_item.site_url',
    'archive_job.site_url',
    'archive_scan_item.site_url',
    'archive_scan_item.full_url_norm',
    'archive_scan_state.site_url',
    'archive_agent_site.site_url',
    'archive_agent_worker.site_url',
    'archive_site_tree.site_url',
    'doc_access_summary.site_url',
    'doc_access_summary.doc_url_norm',
    'access_collector_state.site_url',
    'archive_policy.scope_site_url',
    'server_node.site_url',
    'site_collection.url'
)

$statements = New-Object System.Collections.Generic.List[string]
$statements.Add("DECLARE @old sysname = '$oldSchemeHost';")
$statements.Add("DECLARE @new sysname = '$newSchemeHost';")
foreach ($pair in $urlCols) {
    $parts = $pair -split '\.'
    $statements.Add(("UPDATE {0} SET {1} = REPLACE({1}, @old, @new) WHERE {1} LIKE @old + '%';" -f $parts[0], $parts[1]))
}
# site_collection.host 存的就是主机（无 scheme）
$statements.Add("UPDATE site_collection SET host = @newHost WHERE host = @oldHost OR host LIKE @oldHost + ':%';")
$statements.Add("SELECT 'site_collection.host 残留' AS chk, COUNT(*) AS n FROM site_collection WHERE host LIKE '%$OldHost%';")

$before = New-Object System.Collections.Generic.List[string]
foreach ($pair in $urlCols) {
    $parts = $pair -split '\.'
    $before.Add(("SELECT '{0}.{1}' AS col, COUNT(*) AS n FROM {0} WHERE {1} LIKE '%{2}%'" -f $parts[0], $parts[1], $OldHost))
}
$before.Add("SELECT 'site_collection.host' AS col, COUNT(*) AS n FROM site_collection WHERE host LIKE '%$OldHost%'")
$beforeSql = ($before -join "`nUNION ALL`n") + ';'

W ('== 改动前：库里还指向 ' + $OldHost + ' 的行数 ==')
& $SqlExecPath -Query $beforeSql -LogPath (Join-Path (Split-Path -Parent $LogPath) 'repoint-host-before.log') | Out-Null
Get-Content -LiteralPath (Join-Path (Split-Path -Parent $LogPath) 'repoint-host-before.log') -Encoding UTF8 | Select-Object -Skip 1 | ForEach-Object { W ('  ' + $_) }

if ($DryRun) {
    W ''
    W '== -DryRun：以下 SQL 未执行 =='
    foreach ($s in $statements) { if ($s -like 'UPDATE*') { W ('  ' + $s) } }
    W 'repoint-host-done'
    return
}
if (-not $WriteConfirm) { W '改数据需要 -WriteConfirm（或先用 -DryRun 看清单）'; W 'repoint-host-done'; return }

# site_collection 的 host 用单独变量
$statements.Insert(2, "DECLARE @oldHost sysname = '$OldHost';")
$statements.Insert(3, "DECLARE @newHost sysname = '$NewHost';")
$sql = ($statements -join "`n")
W ''
W '== 执行重指向 =='
& $SqlExecPath -Query $sql -WriteConfirm -LogPath (Join-Path (Split-Path -Parent $LogPath) 'repoint-host-apply.log') | Out-Null
Get-Content -LiteralPath (Join-Path (Split-Path -Parent $LogPath) 'repoint-host-apply.log') -Encoding UTF8 | Select-Object -Skip 1 | ForEach-Object { W ('  ' + $_) }

W ''
W ('== 改动后：库里仍指向 ' + $OldHost + ' 的行数（都应为 0；site_collection.host 检查见上）==')
& $SqlExecPath -Query $beforeSql -LogPath (Join-Path (Split-Path -Parent $LogPath) 'repoint-host-after.log') | Out-Null
Get-Content -LiteralPath (Join-Path (Split-Path -Parent $LogPath) 'repoint-host-after.log') -Encoding UTF8 | Select-Object -Skip 1 | ForEach-Object { W ('  ' + $_) }
W 'repoint-host-done'
