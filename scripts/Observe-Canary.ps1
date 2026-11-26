# ============================================================
# Observe-Canary.ps1 — 金丝雀 24h 连续观察快照（AC-18）
# 用法: powershell -File scripts\Observe-Canary.ps1 -SqlServer 192.0.2.6 -SqlUser sa -SqlPassword '***'
# 输出: 心跳延迟 / 批次连续性 / 模块状态 / 预警计数（可用于 schtasks 定时快照）
# PS 5.1 兼容。
# ============================================================
param(
    [string]$SqlServer = "192.0.2.6",
    [string]$Database = "SharePointMonitoring",
    [string]$SqlUser = "sa",
    [string]$SqlPassword
)
if (-not $SqlPassword) { Write-Host "Usage: -SqlPassword required"; exit 1 }

$cs = "Server=$SqlServer;Database=$Database;User Id=$SqlUser;Password=$SqlPassword;TrustServerCertificate=True;Encrypt=False;Connect Timeout=15"
function Q([string]$query) {
    try {
        $conn = New-Object System.Data.SqlClient.SqlConnection $cs
        $conn.Open()
        $cmd = $conn.CreateCommand(); $cmd.CommandText = $query; $cmd.CommandTimeout = 60
        $da = New-Object System.Data.SqlClient.SqlDataAdapter $cmd
        $dt = New-Object System.Data.DataTable
        [void]$da.Fill($dt)
        $conn.Close()
        return $dt
    } catch { Write-Host ("QUERY FAILED: " + $_.Exception.Message); return $null }
}

$now = Get-Date
Write-Host "===== Canary Snapshot $($now.ToString('yyyy-MM-dd HH:mm:ss')) (UTC $($now.ToUniversalTime().ToString('yyyy-MM-dd HH:mm:ss'))) ====="

Write-Host "`n--- server_node (heartbeat lag) ---"
$t = Q "SELECT id, server_name, status, last_heartbeat, DATEDIFF(SECOND, last_heartbeat, SYSUTCDATETIME()) AS lag_sec, desired_config_version, applied_config_version FROM server_node WHERE id IN (14,22)"
if ($t) { $t | Format-Table -AutoSize | Out-String | Write-Host }

Write-Host "--- ingest_batch continuity (last 8 rows) ---"
$t = Q "SELECT TOP 8 id, agent_id, received_at, record_count FROM ingest_batch ORDER BY id DESC"
if ($t) { $t | Format-Table -AutoSize | Out-String | Write-Host }

Write-Host "--- module runtime state (enabled) ---"
$t = Q "SELECT server_node_id, module_key, effective_enabled, config_source, runtime_state FROM agent_module_runtime_status WHERE effective_enabled = 1 ORDER BY server_node_id, module_key"
if ($t) { $t | Format-Table -AutoSize | Out-String | Write-Host }

Write-Host "--- alert_event open count ---"
$t = Q "SELECT status, COUNT(*) AS cnt FROM alert_event GROUP BY status"
if ($t) { $t | Format-Table -AutoSize | Out-String | Write-Host }

Write-Host "--- data volume today (UTC) ---"
$t = Q "SELECT (SELECT COUNT(*) FROM ingest_batch WHERE received_at > DATEADD(HOUR,-24,SYSUTCDATETIME())) AS batches_24h,
               (SELECT COUNT(*) FROM iis_request_raw WHERE request_time > DATEADD(HOUR,-24,SYSUTCDATETIME())) AS iis_rows_24h,
               (SELECT COUNT(*) FROM uls_log_raw WHERE timestamp > DATEADD(HOUR,-24,SYSUTCDATETIME())) AS uls_rows_24h"
if ($t) { $t | Format-Table -AutoSize | Out-String | Write-Host }

Write-Host "===== Snapshot end ====="
