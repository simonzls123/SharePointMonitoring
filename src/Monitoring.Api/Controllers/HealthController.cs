using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Monitoring.Infrastructure;

namespace Monitoring.Api.Controllers;

/// <summary>只读全链路健康检查：数据库、schema、节点、Worker、关键数据源和 spool。</summary>
[ApiController]
[Route("api/health")]
public sealed class HealthController : ControllerBase
{
    private sealed record HealthNodeRow(
        long Id, string ServerName, string ServerRole, string Status,
        DateTime? LastHeartbeat, int? SpoolBatchCount, long? SpoolBytes, int? IisCursorLagSeconds);

    private readonly MonitoringDbContext _db;
    private readonly IConfiguration? _configuration;

    public HealthController(MonitoringDbContext db, IConfiguration? configuration = null)
    {
        _db = db;
        _configuration = configuration;
    }

    [HttpGet("full")]
    public async Task<IActionResult> Full(CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var dbOk = false;
        try { dbOk = await _db.Database.CanConnectAsync(ct); }
        catch { }

        string? schema = null;
        if (dbOk)
        {
            try
            {
                schema = await _db.Database
                    .SqlQueryRaw<string>("SELECT TOP 1 script_name AS Value FROM schema_migration_history ORDER BY script_name DESC")
                    .FirstOrDefaultAsync(ct);
            }
            catch { }
        }

        var nodeRows = dbOk
            ? await _db.ServerNodes.AsNoTracking()
                .Where(x => (x.AgentRole == null || x.AgentRole != "ARCHIVE") &&
                            (x.ServerRole == null || x.ServerRole != "ARCHIVE"))
                .Select(x => new HealthNodeRow(
                    x.Id, x.ServerName, x.ServerRole, x.Status, x.LastHeartbeat,
                    x.SpoolBatchCount, x.SpoolBytes, x.IisCursorLagSeconds))
                .ToListAsync(ct)
            : new List<HealthNodeRow>();

        var workerLast = dbOk
            ? await _db.WorkerHeartbeats.AsNoTracking().MaxAsync(x => (DateTime?)x.LastSeenUtc, ct)
            : null;
        var perfLast = dbOk
            ? await _db.ServerPerfs.AsNoTracking().MaxAsync(x => (DateTime?)x.CollectTime, ct)
            : null;
        var qualityLast = dbOk
            ? await _db.RequestQuality5mins.AsNoTracking().MaxAsync(x => (DateTime?)x.BucketStart, ct)
            : null;
        var sqlLast = dbOk
            ? await _db.SqlPerfs.AsNoTracking().MaxAsync(x => (DateTime?)x.CollectTime, ct)
            : null;

        var components = new List<object>();
        void Add(string name, bool? healthy, string detail, DateTime? lastSeen = null)
            => components.Add(new { name, status = healthy == true ? "PASS" : healthy == false ? "FAIL" : "UNKNOWN", detail, lastSeenUtc = lastSeen });

        Add("database", dbOk, dbOk ? "Monitoring DB 可连接" : "Monitoring DB 不可连接");
        Add("schema", schema != null, schema ?? "未找到 schema_migration_history",
            schema != null ? now : null);
        Add("worker", workerLast.HasValue && now - workerLast.Value <= TimeSpan.FromMinutes(10),
            workerLast.HasValue
                ? $"Worker 心跳 {Math.Round((now - workerLast.Value).TotalMinutes, 1)} 分钟前"
                : "没有 Worker 心跳",
            workerLast);
        Add("wfe_data", perfLast.HasValue && now - perfLast.Value <= TimeSpan.FromMinutes(10),
            perfLast.HasValue
                ? $"WFE 性能数据 {Math.Round((now - perfLast.Value).TotalMinutes, 1)} 分钟前"
                : "没有 WFE 性能数据",
            perfLast);
        Add("request_quality", qualityLast.HasValue && now - qualityLast.Value <= TimeSpan.FromMinutes(15),
            qualityLast.HasValue
                ? $"请求质量数据 {Math.Round((now - qualityLast.Value).TotalMinutes, 1)} 分钟前"
                : "没有请求质量数据",
            qualityLast);
        Add("sql_data", sqlLast.HasValue && now - sqlLast.Value <= TimeSpan.FromMinutes(10),
            sqlLast.HasValue
                ? $"SQL 数据 {Math.Round((now - sqlLast.Value).TotalMinutes, 1)} 分钟前"
                : "没有 SQL 数据",
            sqlLast);

        var (archiveStorageOk, archiveStorageDetail) = await CheckArchiveStorageAsync(ct);
        Add("archive_storage", archiveStorageOk, archiveStorageDetail);

        var staleAgents = nodeRows.Count(x =>
            !x.LastHeartbeat.HasValue || now - x.LastHeartbeat.Value > TimeSpan.FromMinutes(15));
        var spoolBatches = nodeRows.Sum(x => x.SpoolBatchCount ?? 0);
        var spoolBytes = nodeRows.Sum(x => x.SpoolBytes ?? 0);
        // One transient batch is normal while the uploader drains. Only sustained
        // backlog (5 batches or 5 MiB) indicates a data-plane problem.
        var spoolHealthy = spoolBatches <= 5 && spoolBytes <= 5L * 1024 * 1024;
        Add("agents", staleAgents == 0 && nodeRows.Count > 0,
            $"节点 {nodeRows.Count} 个，15 分钟未心跳 {staleAgents} 个");
        Add("spool", spoolHealthy,
            $"待补传批次 {spoolBatches}，字节 {spoolBytes}（告警阈值 5 批/5 MiB）");

        var failed = !dbOk || !archiveStorageOk || staleAgents > 0 || !spoolHealthy ||
                     !workerLast.HasValue || now - workerLast.Value > TimeSpan.FromMinutes(10) ||
                     !perfLast.HasValue || now - perfLast.Value > TimeSpan.FromMinutes(10) ||
                     !sqlLast.HasValue || now - sqlLast.Value > TimeSpan.FromMinutes(10);
        var degraded = !failed &&
                       (!qualityLast.HasValue || now - qualityLast.Value > TimeSpan.FromMinutes(15));
        var status = !dbOk ? "UNHEALTHY" : failed ? "DEGRADED" : degraded ? "DEGRADED" : "HEALTHY";
        var reason = status == "HEALTHY"
            ? "数据库、schema、节点、Worker、WFE/请求/SQL 数据和 spool 均正常"
            : status == "UNHEALTHY"
                ? "Monitoring DB 不可连接"
                : "至少一个采集或 Worker 组件失败/过期，请查看 components";
        return Ok(new
        {
            status,
            reason,
            checkedAt = now,
            schema,
            nodes = nodeRows,
            components
        });
    }

    /// <summary>
    /// 不实例化归档存储（错误路径本身会抛异常），只检查有效配置是否能构造本地根目录。
    /// 这样 IIS 总体健康不会被“API 能启动、归档却全 500”的配置错误掩盖。
    /// </summary>
    private async Task<(bool Ok, string Detail)> CheckArchiveStorageAsync(CancellationToken ct)
    {
        var backend = _configuration?["Archive:Backend"] ?? "Local";
        var root = _configuration?["Archive:StorageRoot"];
        var container = _configuration?["Archive:AzureBlob:Container"];
        try
        {
            var setting = await _db.ArchiveStorageSettings.AsNoTracking()
                .OrderBy(x => x.Id)
                .FirstOrDefaultAsync(ct);
            if (setting != null)
            {
                if (!string.IsNullOrWhiteSpace(setting.Backend)) backend = setting.Backend;
                if (!string.IsNullOrWhiteSpace(setting.StorageRoot)) root = setting.StorageRoot;
                if (!string.IsNullOrWhiteSpace(setting.AzureContainer)) container = setting.AzureContainer;
            }
        }
        catch
        {
            // Schema 尚未完整时仍可报告配置表面状态；数据库错误由 database/schema 组件负责。
        }

        if (string.Equals(backend, "AzureBlob", StringComparison.OrdinalIgnoreCase))
        {
            var configured = !string.IsNullOrWhiteSpace(_configuration?["Archive:AzureBlob:ConnectionString"]);
            return (configured, configured
                ? $"Azure Blob 已配置，容器 {container ?? "sp-archive"}"
                : "Archive:Backend=AzureBlob，但未配置连接串");
        }

        var value = (root ?? string.Empty).Trim();
        if (value.Length == 0)
            return (false, "Archive:StorageRoot 为空");
        if (value.Contains('<') || value.Contains('>'))
            return (false, $"Archive:StorageRoot 仍是部署占位符：{value}");
        if (!Path.IsPathFullyQualified(value))
            return (false, $"Archive:StorageRoot 不是绝对路径：{value}");

        var parent = Path.GetDirectoryName(value);
        var accessible = Directory.Exists(value) ||
                         (!string.IsNullOrWhiteSpace(parent) && Directory.Exists(parent));
        return (accessible, accessible
            ? $"本地归档根目录已定位：{value}"
            : $"本地归档根目录的父路径不存在：{value}");
    }

    /// <summary>
    /// 安装后真实验收：按 AgentId/角色检查心跳、模块运行状态、真实入库批次和目标表新鲜度。
    /// 服务 Running 只代表进程启动，本接口要求数据面同时通过。
    /// </summary>
    [HttpGet("installation")]
    public async Task<IActionResult> Installation(
        [FromQuery] string agentId, [FromQuery] string? role = null, [FromQuery] DateTime? sinceUtc = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(agentId))
            return BadRequest(new { message = "agentId 不能为空" });
        var now = DateTime.UtcNow;
        if (sinceUtc.HasValue && (sinceUtc.Value > now.AddMinutes(1) || sinceUtc.Value < now.AddDays(-1)))
            return BadRequest(new { message = "sinceUtc must be within the last day" });
        var freshAfter = sinceUtc?.ToUniversalTime() ?? now.AddMinutes(-10);
        var node = await _db.ServerNodes.AsNoTracking()
            .FirstOrDefaultAsync(x => x.AgentId == agentId, ct);
        if (node == null)
            return NotFound(new { status = "FAIL", message = $"server_node 中找不到 AgentId={agentId}" });

        var heartbeatAge = node.LastHeartbeat.HasValue
            ? (now - node.LastHeartbeat.Value).TotalMinutes : (double?)null;
        var modules = await _db.AgentModuleRuntimeStatuses.AsNoTracking()
            .Where(x => x.ServerNodeId == node.Id)
            .OrderBy(x => x.ModuleKey)
            .Select(x => new
            {
                x.ModuleKey, x.EffectiveEnabled, x.RuntimeState, x.LastSuccessUtc,
                x.LastErrorCode, x.LastErrorMessage, x.CursorLagSeconds, x.BacklogRecords
            }).ToListAsync(ct);
        var recentBatchCount = await _db.IngestBatches.AsNoTracking()
            .CountAsync(x => x.AgentId == agentId && x.ReceivedAt >= freshAfter, ct);
        var normalizedRole = string.IsNullOrWhiteSpace(role)
            ? (node.ServerRole == "SQL" ? "SqlCollector" : node.AgentRole ?? "WfeAgent")
            : role;
        DateTime? targetLatest = null;
        DateTime? processReceivedUtc = null;
        DateTime? processObservedUtc = null;
        var processOnly = false;
        var processMonitoringEnabled = modules.Any(x =>
            x.ModuleKey == "ProcessMonitoring" && x.EffectiveEnabled);
        if (processMonitoringEnabled)
        {
            var processLatest = await _db.ProcessActivityLatest.AsNoTracking()
                .SingleOrDefaultAsync(x => x.ServerId == node.Id, ct);
            processObservedUtc = processLatest?.ObservedUtc;
            processReceivedUtc = processLatest?.ReceivedUtc;
        }
        string targetName = "";
        if (string.Equals(normalizedRole, "SqlCollector", StringComparison.OrdinalIgnoreCase) ||
            node.ServerRole == "SQL")
        {
            targetName = "sql_perf_1min";
            targetLatest = await _db.SqlPerfs.AsNoTracking()
                .Where(x => x.SqlServerId == node.Id)
                .MaxAsync(x => (DateTime?)x.CollectTime, ct);
        }
        else if (string.Equals(normalizedRole, "FarmInventory", StringComparison.OrdinalIgnoreCase))
        {
            targetName = "sharepoint_health_snapshot";
            targetLatest = await _db.SharePointHealthSnapshots.AsNoTracking()
                .Where(x => x.CollectorId == agentId || x.ServerNodeId == node.Id)
                .MaxAsync(x => (DateTime?)x.CollectedAtUtc, ct);
        }
        else if (!modules.Any(x => x.ModuleKey == "Performance" && x.EffectiveEnabled) &&
            processMonitoringEnabled)
        {
            // Process monitoring uploads independently of the legacy metrics/batch pipeline.
            // A process-only APP node must prove a fresh persisted snapshot, not an unused table.
            processOnly = true;
            targetName = "process_activity_latest";
            targetLatest = processObservedUtc;
        }
        else
        {
            targetName = "server_perf_1min";
            targetLatest = await _db.ServerPerfs.AsNoTracking()
                .Where(x => x.ServerId == node.Id)
                .MaxAsync(x => (DateTime?)x.CollectTime, ct);
        }

        var checks = new List<object>
        {
            new { name = "server_node", pass = true, detail = $"id={node.Id}, role={node.ServerRole}, agentRole={node.AgentRole}" },
            new { name = "heartbeat", pass = heartbeatAge is <= 5 && node.LastHeartbeat >= freshAfter,
                detail = heartbeatAge.HasValue ? $"{heartbeatAge:0.0} 分钟前" : "没有心跳" },
            new { name = "agent_modules", pass = modules.Any(x => x.EffectiveEnabled && (x.RuntimeState is "Running" or "Degraded" or "Starting") && x.LastSuccessUtc >= freshAfter),
                detail = $"{modules.Count} 个模块，最近成功 {modules.Where(x => x.LastSuccessUtc.HasValue).Select(x => x.LastSuccessUtc).Max():O}" },
            new { name = processOnly ? "process_activity_delivery" : "ingest_batch",
                pass = processOnly ? processReceivedUtc >= freshAfter && processReceivedUtc <= now.AddSeconds(10) : recentBatchCount > 0,
                detail = processOnly ? $"进程快照接收时间 {processReceivedUtc:O}" : $"验收窗口内 {recentBatchCount} 批" },
            new { name = targetName, pass = targetLatest.HasValue && now - targetLatest.Value <= (processOnly ? TimeSpan.FromSeconds(20) : TimeSpan.FromMinutes(15)) && targetLatest >= freshAfter && targetLatest <= now.AddSeconds(10),
                detail = targetLatest.HasValue ? $"{Math.Round((now - targetLatest.Value).TotalMinutes, 1)} 分钟前" : "没有目标表数据" }
        };
        if (processMonitoringEnabled && !processOnly)
        {
            checks.Add(new
            {
                name = "process_activity_delivery",
                pass = processReceivedUtc >= freshAfter &&
                       processReceivedUtc <= now.AddSeconds(10) &&
                       processObservedUtc.HasValue &&
                       now - processObservedUtc.Value <= TimeSpan.FromSeconds(20),
                detail = $"进程快照采集 {processObservedUtc:O}，接收 {processReceivedUtc:O}"
            });
        }
        var pass = checks.All(x => (bool)x.GetType().GetProperty("pass")!.GetValue(x)!);
        return Ok(new
        {
            status = pass ? "PASS" : "FAIL",
            agentId,
            role = normalizedRole,
            checkedAt = now,
            verifiedSinceUtc = freshAfter,
            targetLatest,
            node = new { node.Id, node.ServerName, node.ServerRole, node.AgentRole, node.Status, node.LastHeartbeat, node.SpoolBatchCount, node.SpoolBytes },
            modules,
            checks,
            repairHints = pass ? Array.Empty<string>() : new[]
            {
                "确认服务以正确账号运行并已 Start-Service。",
                "检查 Agent appsettings 的 AgentId/Token/中心地址或 SqlCollector 的 SQL 连接。",
                "启用至少一个采集模块，并等待一个真实批次入库。",
                "若心跳正常但目标表为空，查看 Agent/Collector Application 日志和 spool 状态。"
            }
        });
    }
}
