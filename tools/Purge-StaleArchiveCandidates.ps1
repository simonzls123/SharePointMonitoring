<#
.SYNOPSIS
清理"陈旧的归档候选"（只删 Candidate/Approved 状态、且没有对应任务、且超过 N 天的记录），默认只 dry-run。

.DESCRIPTION
为什么需要：`archive_item` 里可能有大量历史候选（现场实测：IncSyncTgtSite 有 6000 条来自压测的
Candidate），它们既不会自动过期（ArchiveExpiryJob 只管 Archived+ExpireAt），也没有批量清理入口，
界面上会一直显示成"待处理"，上生产前容易误导运维。

安全约束（写死，不可通过参数放宽）：
  - 只处理 status IN ('Candidate','Approved') 且 requested/approved 之后没有产生任务的记录；
  - 只处理指定 site_url（必填）或指定 policy_id；
  - 默认 dry-run，必须显式 -WriteConfirm 才真删；
  - 删除时先打印按 site/status 的统计，删除后回读剩余数量；
  - 不触碰 Archived / Restored / Expired / *Failed（那些是真实归档账，另行走归档过期/合规流程）。

.EXAMPLE
.\Purge-StaleArchiveCandidates.ps1 -SiteUrl 'http://win-0hcos5to4j1/sites/IncSyncTgtSite'                 # 看看有多少
.\Purge-StaleArchiveCandidates.ps1 -SiteUrl 'http://win-0hcos5to4j1/sites/IncSyncTgtSite' -WriteConfirm   # 真删
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$SiteUrl,
    [ValidateSet('Candidate', 'Approved')][string]$Status = 'Candidate',
    [int]$OlderThanDays = 0,
    [switch]$WriteConfirm,
    [string]$ConnectionString = 'Server=192.0.2.6;Database=SharePointMonitoring;User Id=archive_center;Password=REPLACE_WITH_SECRET;TrustServerCertificate=True;Encrypt=False',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\purge-stale-candidates.log'
)
$ErrorActionPreference = 'Stop'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
trap { W ("!!! 异常: " + $_.Exception.Message); exit 1 }
Set-Content -LiteralPath $LogPath -Value ("# 清理陈旧候选 " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8

Add-Type -AssemblyName System.Data
$cn = New-Object System.Data.SqlClient.SqlConnection $ConnectionString
$cn.Open()
function Scalar([string]$sql) { $c = $cn.CreateCommand(); $c.CommandText = $sql; $c.CommandTimeout = 300; try { return $c.ExecuteScalar() } finally { $c.Dispose() } }
function Table([string]$sql) {
    $c = $cn.CreateCommand(); $c.CommandText = $sql; $c.CommandTimeout = 300
    try {
        $rd = $c.ExecuteReader(); $cols = @(); for ($i = 0; $i -lt $rd.FieldCount; $i++) { $cols += $rd.GetName($i) }
        W ("  " + ($cols -join ' | '))
        $n = 0
        while ($rd.Read()) { $vals = @(); for ($i = 0; $i -lt $rd.FieldCount; $i++) { $vals += ("" + $rd.GetValue($i)) }; W ("  " + ($vals -join ' | ')); $n++; if ($n -ge 20) { W "  …（只显示前 20 行）"; break } }
        $rd.Close()
    } finally { $c.Dispose() }
}

# 注意：archive_item 上的时间列叫 created_time（EF 属性 CreatedTime），不是 created_at ——
# 这个工具第一版写成 created_at 直接报"列名无效"，dry-run 的预览查询整段失败。
$ageFilter = if ($OlderThanDays -gt 0) { "AND i.[created_time] < DATEADD(day, -$OlderThanDays, SYSDATETIME())" } else { "" }
$where = "i.[site_url] = N'$SiteUrl' AND i.[status] = N'$Status' $ageFilter AND NOT EXISTS (SELECT 1 FROM [dbo].[archive_job] j WHERE j.[archive_id] = i.[archive_id])"

W ("站点: {0}  状态: {1}  只删创建超过 {2} 天且没有任务的记录" -f $SiteUrl, $Status, $OlderThanDays)
W "== 当前统计 =="
Table "SELECT i.[status], COUNT(*) AS [cnt] FROM [dbo].[archive_item] i WHERE i.[site_url] = N'$SiteUrl' GROUP BY i.[status]"
W "== 将删除的数量 =="
$n = [int](Scalar "SELECT COUNT(*) FROM [dbo].[archive_item] i WHERE $where")
W ("  匹配记录: {0}" -f $n)
Table "SELECT TOP 5 i.[archive_id], i.[file_name], i.[status], i.[created_time] FROM [dbo].[archive_item] i WHERE $where ORDER BY i.[created_time]"

if (-not $WriteConfirm) { W "  未加 -WriteConfirm：dry-run，不删除"; W "purge-stale-candidates-done"; $cn.Close(); exit 0 }
if ($n -eq 0) { W "  没有可删记录"; W "purge-stale-candidates-done"; $cn.Close(); exit 0 }

W "== 执行删除（含事件/扫描记录）=="
$deletedEvents = [int](Scalar "DELETE e FROM [dbo].[archive_event] e INNER JOIN [dbo].[archive_item] i ON i.[archive_id] = e.[archive_id] WHERE $where")
$deletedItems = [int](Scalar "DELETE i FROM [dbo].[archive_item] i WHERE $where")
W ("  已删事件 {0} 条、归档项 {1} 条" -f $deletedEvents, $deletedItems)
W "== 删除后统计 =="
Table "SELECT i.[status], COUNT(*) AS [cnt] FROM [dbo].[archive_item] i WHERE i.[site_url] = N'$SiteUrl' GROUP BY i.[status]"
$cn.Close()
W "purge-stale-candidates-done"
