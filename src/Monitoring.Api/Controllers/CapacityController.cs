using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;
using Monitoring.Api.Services;
using Monitoring.Infrastructure;
using Monitoring.Infrastructure.Entities;

namespace Monitoring.Api.Controllers;

/// <summary>
/// 小时级容量查询。只读取 Worker 生成的小时表，不在这里扫描 1 分钟或 5 分钟明细。
/// </summary>
[ApiController]
[Route("api/capacity")]
public sealed class CapacityController : ApiControllerBase
{
    private readonly MonitoringDbContext _db;
    public CapacityController(MonitoringDbContext db) => _db = db;

    [HttpGet("hourly")]
    public async Task<IActionResult> Hourly(
        [FromQuery] int withinHours = 720,
        [FromQuery] long? serverId = null,
        [FromQuery] long[]? serverIds = null)
    {
        var hours = Math.Clamp(withinHours, 1, 2160);
        var since = DateTime.UtcNow.AddHours(-hours);
        var query = _db.CapacityHourlies.AsNoTracking().Where(x => x.BucketStart >= since);
        if (serverIds is { Length: > 0 })
        {
            var ids = serverIds.ToList();
            query = query.Where(x => ids.Contains(x.ServerId));
        }
        else if (serverId.HasValue) query = query.Where(x => x.ServerId == serverId);

        // 先查容量表，再在内存中补服务器名，避免把容量表与配置表的 EF 左连接
        // 翻译成不可控 SQL；容量表本身已经有时间窗和服务器过滤。
        var values = await query.OrderBy(x => x.BucketStart).ThenBy(x => x.ServerId).ToListAsync();
        var serverNames = await _db.ServerNodes.AsNoTracking()
            .ToDictionaryAsync(x => x.Id, x => x.ServerName);
        var rows = values.Select(capacity => new
        {
            capacity.BucketStart,
            capacity.ServerId,
            serverName = serverNames.GetValueOrDefault(capacity.ServerId, $"Server-{capacity.ServerId}"),
            capacity.ActiveUserCount,
            capacity.PeakActiveUsers5m,
            capacity.RequestCount,
            capacity.DynamicRequestCount,
            capacity.PeakRps,
            capacity.AverageRps,
            capacity.P95Ms,
            capacity.P99Ms,
            capacity.P50Ms,
            capacity.P75Ms,
            capacity.Slow1sCount,
            capacity.Slow3sCount,
            capacity.Slow5sCount,
            capacity.StaticRequestCount,
            capacity.Auth401Count,
            capacity.FileSizeSmallCount,
            capacity.FileSize1To10MbCount,
            capacity.FileSize10To100MbCount,
            capacity.FileSizeOver100MbCount,
            capacity.Error4xxCount,
            capacity.Error5xxCount,
            capacity.Status503Count,
            capacity.BytesSent,
            capacity.BytesReceived,
            capacity.WebDavOperationCount,
            capacity.AutomationRequestCount
        }).ToList();

        return Ok(new { since, until = DateTime.UtcNow, withinHours = hours, items = rows });
    }

    [HttpGet("latest")]
    public async Task<IActionResult> Latest(
        [FromQuery] long? serverId = null,
        [FromQuery] long[]? serverIds = null)
    {
        var query = _db.CapacityHourlies.AsNoTracking();
        if (serverIds is { Length: > 0 })
        {
            var ids = serverIds.ToList();
            query = query.Where(x => ids.Contains(x.ServerId));
        }
        else if (serverId.HasValue) query = query.Where(x => x.ServerId == serverId);
        var latest = await query.MaxAsync(x => (DateTime?)x.BucketStart);
        if (latest == null) return Ok(new { bucketStart = (DateTime?)null, items = Array.Empty<object>() });

        var rows = await query.Where(x => x.BucketStart == latest)
            .OrderBy(x => x.ServerId)
            .Select(x => new
            {
                x.ServerId,
                x.BucketStart,
                x.ActiveUserCount,
                x.PeakActiveUsers5m,
                x.RequestCount,
                x.DynamicRequestCount,
                x.PeakRps,
                x.AverageRps,
                x.P95Ms,
                x.P99Ms,
                x.Error4xxCount,
                x.Error5xxCount,
                x.Status503Count,
                x.BytesSent,
                x.BytesReceived,
                x.WebDavOperationCount,
                x.AutomationRequestCount
            }).ToListAsync();
        return Ok(new { bucketStart = latest, items = rows });
    }

    [HttpGet("server-perf-hourly")]
    public async Task<IActionResult> ServerPerfHourly(
        [FromQuery] int withinHours = 720,
        [FromQuery] long? serverId = null,
        [FromQuery] long[]? serverIds = null)
    {
        var hours = Math.Clamp(withinHours, 1, 2160);
        var since = DateTime.UtcNow.AddHours(-hours);
        var query = _db.ServerPerfHourlies.AsNoTracking().Where(x => x.BucketStart >= since);
        if (serverIds is { Length: > 0 })
        {
            var ids = serverIds.ToList();
            query = query.Where(x => ids.Contains(x.ServerId));
        }
        else if (serverId.HasValue) query = query.Where(x => x.ServerId == serverId);
        var values = await query.OrderBy(x => x.BucketStart).ThenBy(x => x.ServerId).ToListAsync();
        var serverNames = await _db.ServerNodes.AsNoTracking().ToDictionaryAsync(x => x.Id, x => x.ServerName);
        var items = values.Select(x => new
        {
            x.BucketStart,
            x.ServerId,
            serverName = serverNames.GetValueOrDefault(x.ServerId, $"Server-{x.ServerId}"),
            x.SampleCount,
            x.CpuAvg,
            x.CpuP95,
            x.CpuMax,
            x.ProcessorQueueAvg,
            x.ProcessorQueueP95,
            x.MemoryAvailableMinMb,
            x.MemoryAvailableAvgPercent,
            x.DiskFreeMinPercent,
            x.IisConnectionsAvg,
            x.IisConnectionsPeak,
            x.AspnetRequestsQueuedP95,
            x.AspnetRequestWaitMsP95,
            x.DiskReadLatencyMsP95,
            x.DiskWriteLatencyMsP95,
            x.DiskReadIopsAvg,
            x.DiskWriteIopsAvg,
            x.NicUtilizationPercentP95,
            x.AspnetRequestsPerSecAvg,
            x.AspnetRequestsExecutingP95,
            x.AspnetRequestsRejectedTotal,
            x.GcTimePercentP95,
            x.PagesPerSecAvg,
            x.W3wpCpuPercentP95,
            x.W3wpPrivateBytesMax,
            x.W3wpThreadsMax
        }).ToList();
        return Ok(new { since, until = DateTime.UtcNow, withinHours = hours, items });
    }

    [HttpGet("sql-perf-hourly")]
    public async Task<IActionResult> SqlPerfHourly(
        [FromQuery] int withinHours = 720,
        [FromQuery] long? sqlServerId = null,
        [FromQuery] long[]? serverIds = null)
    {
        var hours = Math.Clamp(withinHours, 1, 2160);
        var since = DateTime.UtcNow.AddHours(-hours);
        var query = _db.SqlPerfHourlies.AsNoTracking().Where(x => x.BucketStart >= since);
        if (serverIds is { Length: > 0 })
        {
            var ids = serverIds.ToList();
            query = query.Where(x => ids.Contains(x.SqlServerId));
        }
        else if (sqlServerId.HasValue) query = query.Where(x => x.SqlServerId == sqlServerId.Value);
        var values = await query.OrderBy(x => x.BucketStart).ThenBy(x => x.SqlServerId).ToListAsync();
        return Ok(new
        {
            since,
            until = DateTime.UtcNow,
            withinHours = hours,
            items = values
        });
    }

    [HttpGet("sharepoint-health-hourly")]
    public async Task<IActionResult> SharePointHealthHourly(
        [FromQuery] int withinHours = 720,
        [FromQuery] long? serverId = null,
        [FromQuery] long[]? serverIds = null)
    {
        var hours = Math.Clamp(withinHours, 1, 2160);
        var since = DateTime.UtcNow.AddHours(-hours);
        var query = _db.SharePointHealthHourlies.AsNoTracking().Where(x => x.BucketStart >= since);
        if (serverIds is { Length: > 0 })
        {
            var ids = serverIds.ToList();
            query = query.Where(x => ids.Contains(x.ServerId));
        }
        else if (serverId.HasValue) query = query.Where(x => x.ServerId == serverId.Value);
        var values = await query.OrderBy(x => x.BucketStart).ThenBy(x => x.ServerId).ToListAsync();
        var names = await _db.ServerNodes.AsNoTracking().ToDictionaryAsync(x => x.Id, x => x.ServerName);
        return Ok(new
        {
            since, until = DateTime.UtcNow, withinHours = hours,
            items = values.Select(x => new
            {
                x.BucketStart, x.ServerId,
                serverName = names.GetValueOrDefault(x.ServerId, $"Server-{x.ServerId}"),
                x.HealthAnalyzerCriticalCount, x.HealthAnalyzerWarningCount,
                x.TimerJobFailureCount, x.SearchErrorCount, x.UlsUnexpectedCount,
                x.AppPoolUnplannedRecycleCount, x.WfeServiceHealthy, x.SearchServiceHealthy,
                x.DistributedCacheHealthy, x.SearchCrawlStatus, x.SearchCrawlDurationMinutes,
                x.SearchQueryErrorCount, x.SearchCrawlErrorCount, x.OfficeOnlineHealthy,
                x.Status, x.Reason
            })
        });
    }

    /// <summary>OM 平台健康原始快照（可下钻到 Health Analyzer / Timer Job / Search 的真实原因）。</summary>
    [HttpGet("sharepoint-health-snapshots")]
    public async Task<IActionResult> SharePointHealthSnapshots(
        [FromQuery] int withinHours = 24,
        [FromQuery] long? serverId = null,
        [FromQuery] long[]? serverIds = null)
    {
        var hours = Math.Clamp(withinHours, 1, 720);
        var since = DateTime.UtcNow.AddHours(-hours);
        var query = _db.SharePointHealthSnapshots.AsNoTracking().Where(x => x.CollectedAtUtc >= since);
        if (serverIds is { Length: > 0 })
        {
            var ids = serverIds.ToList();
            query = query.Where(x => x.ServerNodeId.HasValue && ids.Contains(x.ServerNodeId.Value));
        }
        else if (serverId.HasValue) query = query.Where(x => x.ServerNodeId == serverId.Value);
        var rows = await query.OrderByDescending(x => x.CollectedAtUtc).Take(2000).ToListAsync();
        return Ok(new { since, until = DateTime.UtcNow, withinHours = hours, items = rows });
    }

    /// <summary>Health Analyzer 逐条报告与服务应用状态；用于从小时健康行下钻。</summary>
    [HttpGet("sharepoint-health-details")]
    public async Task<IActionResult> SharePointHealthDetails(
        [FromQuery] DateTime bucketStart, [FromQuery] long serverId)
    {
        var start = new DateTime(bucketStart.Ticks - bucketStart.Ticks % TimeSpan.TicksPerHour,
            DateTimeKind.Utc);
        var end = start.AddHours(1);
        var snapshot = await _db.SharePointHealthSnapshots.AsNoTracking()
            .Where(x => x.ServerNodeId == serverId && x.CollectedAtUtc >= start && x.CollectedAtUtc < end)
            .OrderByDescending(x => x.CollectedAtUtc).FirstOrDefaultAsync();
        if (snapshot == null)
            return Ok(new { bucketStart = start, serverId, snapshot = (object?)null, findings = Array.Empty<object>(), services = Array.Empty<object>() });
        var findings = await _db.SharePointHealthFindings.AsNoTracking()
            .Where(x => x.SnapshotId == snapshot.Id)
            .OrderByDescending(x => x.Severity).ThenBy(x => x.Title).ToListAsync();
        var services = await _db.SharePointServiceStatuses.AsNoTracking()
            .Where(x => x.SnapshotId == snapshot.Id)
            .OrderBy(x => x.ServiceName).ToListAsync();
        return Ok(new { bucketStart = start, serverId, snapshot, findings, services });
    }

    /// <summary>容量结论的数据新鲜度/采集健康，供页面和报告判断 Unknown 的原因。</summary>
    [HttpGet("data-health")]
    public async Task<IActionResult> DataHealth(
        [FromQuery] long? environmentId = null,
        [FromQuery] long[]? serverIds = null)
    {
        var now = DateTime.UtcNow;
        var nodeQuery = _db.ServerNodes.AsNoTracking()
            .Where(x => x.AgentRole == null || x.AgentRole != "ARCHIVE");
        if (environmentId.HasValue) nodeQuery = nodeQuery.Where(x => x.EnvironmentId == environmentId.Value);
        if (serverIds is { Length: > 0 })
        {
            var requestedServerIds = serverIds.ToList();
            nodeQuery = nodeQuery.Where(x => requestedServerIds.Contains(x.Id));
        }
        var nodeRows = await nodeQuery
            .Select(x => new
            {
                x.Id, x.ServerName, x.ServerRole, x.Status, x.LastHeartbeat,
                x.SpoolBatchCount, x.SpoolBytes, x.IisCursorLagSeconds, x.UlsCursorLagSeconds
            }).ToListAsync();
        var nodes = nodeRows.Select(x =>
        {
            var age = x.LastHeartbeat.HasValue ? (now - x.LastHeartbeat.Value).TotalMinutes : (double?)null;
            return new
            {
                x.Id, x.ServerName, x.ServerRole,
                status = x.Status,
                heartbeatAgeMinutes = age.HasValue ? Math.Round(age.Value, 1) : (double?)null,
                heartbeatFresh = age.HasValue && age.Value <= 5,
                x.SpoolBatchCount, x.SpoolBytes,
                x.IisCursorLagSeconds, x.UlsCursorLagSeconds,
                spoolWarning = (x.SpoolBatchCount ?? 0) > 0 || (x.SpoolBytes ?? 0) > 0,
                degradation = age.HasValue && age.Value > 5
                    ? "心跳超过 5 分钟"
                    : (x.SpoolBatchCount ?? 0) > 5 || (x.SpoolBytes ?? 0) > 5L * 1024 * 1024
                        ? "本地 spool 持续积压" : null
            };
        }).ToList();
        var nodeIds = nodeRows.Select(x => x.Id).ToList();
        var nodeNames = nodeRows.Select(x => x.ServerName).ToList();

        // EF 无法把不同实体统一投影成 DateTime? 的泛型表达式，逐表写清楚，
        // 同时显式限制在容量所需的时间窗内，避免 health 接口变成全表扫描。
        var window = now.AddDays(-7);
        var serverPerfQuery = _db.ServerPerfs.AsNoTracking().Where(x => x.CollectTime >= window);
        var serverDetailQuery = _db.ServerPerfDetails.AsNoTracking().Where(x => x.CollectTime >= window);
        var w3wpQuery = _db.W3wpProcesses.AsNoTracking().Where(x => x.CollectTime >= window);
        var sqlPerfQuery = _db.SqlPerfs.AsNoTracking().Where(x => x.CollectTime >= window);
        var request5mQuery = _db.Request5minSummaries.AsNoTracking().Where(x => x.BucketStart >= window);
        var user5mQuery = _db.IisUserActivities.AsNoTracking().Where(x => x.BucketStart >= window);
        var requestQualityQuery = _db.RequestQuality5mins.AsNoTracking().Where(x => x.BucketStart >= window);
        var capacityHourQuery = _db.CapacityHourlies.AsNoTracking().Where(x => x.BucketStart >= window);
        var sqlHourQuery = _db.SqlPerfHourlies.AsNoTracking().Where(x => x.BucketStart >= window);
        var sharePointHealthQuery = _db.SharePointHealthHourlies.AsNoTracking().Where(x => x.BucketStart >= window);
        var platformSnapshotQuery = _db.SharePointHealthSnapshots.AsNoTracking().Where(x => x.CollectedAtUtc >= window);
        if (environmentId.HasValue || serverIds is { Length: > 0 })
        {
            serverPerfQuery = serverPerfQuery.Where(x => nodeIds.Contains(x.ServerId));
            serverDetailQuery = serverDetailQuery.Where(x => nodeIds.Contains(x.ServerId));
            w3wpQuery = w3wpQuery.Where(x => nodeIds.Contains(x.ServerId));
            sqlPerfQuery = sqlPerfQuery.Where(x => nodeIds.Contains(x.SqlServerId));
            request5mQuery = request5mQuery.Where(x => nodeIds.Contains(x.ServerId));
            user5mQuery = user5mQuery.Where(x => nodeIds.Contains(x.ServerId));
            requestQualityQuery = requestQualityQuery.Where(x => nodeIds.Contains(x.ServerId));
            capacityHourQuery = capacityHourQuery.Where(x => nodeIds.Contains(x.ServerId));
            sqlHourQuery = sqlHourQuery.Where(x => nodeIds.Contains(x.SqlServerId));
            sharePointHealthQuery = sharePointHealthQuery.Where(x => nodeIds.Contains(x.ServerId));
            platformSnapshotQuery = platformSnapshotQuery.Where(x =>
                (x.ServerNodeId.HasValue && nodeIds.Contains(x.ServerNodeId.Value)) ||
                nodeNames.Contains(x.MachineName));
        }
        var serverPerf = await serverPerfQuery
            .MaxAsync(x => (DateTime?)x.CollectTime);
        var serverDetail = await serverDetailQuery
            .MaxAsync(x => (DateTime?)x.CollectTime);
        var w3wp = await w3wpQuery
            .MaxAsync(x => (DateTime?)x.CollectTime);
        var sqlPerf = await sqlPerfQuery
            .MaxAsync(x => (DateTime?)x.CollectTime);
        var request5m = await request5mQuery
            .MaxAsync(x => (DateTime?)x.BucketStart);
        var user5m = await user5mQuery
            .MaxAsync(x => (DateTime?)x.BucketStart);
        var requestQuality = await requestQualityQuery
            .MaxAsync(x => (DateTime?)x.BucketStart);
        var capacityHour = await capacityHourQuery
            .MaxAsync(x => (DateTime?)x.BucketStart);
        var sqlHour = await sqlHourQuery
            .MaxAsync(x => (DateTime?)x.BucketStart);
        var sharePointHealth = await sharePointHealthQuery
            .MaxAsync(x => (DateTime?)x.BucketStart);
        var platformSnapshot = await platformSnapshotQuery
            .MaxAsync(x => (DateTime?)x.CollectedAtUtc);
        var workerHeartbeat = await _db.WorkerHeartbeats.AsNoTracking()
            .MaxAsync(x => (DateTime?)x.LastSeenUtc);
        var iisModuleSuccesses = await _db.AgentModuleRuntimeStatuses.AsNoTracking()
            .Where(x => nodeIds.Contains(x.ServerNodeId) && x.ModuleKey == "IisTraffic")
            .Select(x => new { x.ServerNodeId, x.LastSuccessUtc })
            .ToListAsync();
        var requestSourceNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "request_5min_summary", "iis_user_activity_5min", "request_quality_5min",
            "capacity_hourly"
        };
        var wfeNodes = nodes.Where(x => x.ServerRole == "WFE").ToList();
        var recentIisModuleNodes = iisModuleSuccesses
            .Where(x => x.LastSuccessUtc.HasValue && x.LastSuccessUtc.Value >= now.AddMinutes(-15))
            .Select(x => x.ServerNodeId)
            .ToHashSet();
        var requestIdle = wfeNodes.Count > 0 &&
                          wfeNodes.All(x => x.IisCursorLagSeconds == 0 && recentIisModuleNodes.Contains(x.Id));

        SourceHealth Source(string name, DateTime? latest, int staleMinutes)
        {
            var age = latest.HasValue ? (now - latest.Value).TotalMinutes : (double?)null;
            var effectiveStatus = !age.HasValue ? "UNKNOWN"
                    : age.Value <= staleMinutes ? "FRESH" : "STALE";
            if (requestIdle && requestSourceNames.Contains(name) && effectiveStatus == "STALE")
                effectiveStatus = "IDLE";
            return new SourceHealth(
                name,
                latest,
                age.HasValue ? Math.Round(age.Value, 1) : null,
                effectiveStatus,
                staleMinutes);
        }

        var sources = new[]
        {
            Source("request_5min_summary", request5m, 15),
            Source("iis_user_activity_5min", user5m, 15),
            Source("request_quality_5min", requestQuality, 15),
            Source("server_perf_1min", serverPerf, 10),
            Source("server_perf_detail_1min", serverDetail, 10),
            Source("w3wp_process_1min", w3wp, 10),
            Source("sql_perf_1min", sqlPerf, 10),
            Source("capacity_hourly", capacityHour, 90),
            Source("sql_perf_hourly", sqlHour, 90),
            Source("sharepoint_health_hourly", sharePointHealth, 180),
            Source("sharepoint_health_snapshot", platformSnapshot, 180),
            Source("worker_heartbeat", workerHeartbeat, 10)
        };
        var nodeDegraded = nodes.Any(x => x.degradation != null);
        var sourceUnknown = sources.Any(x => x.Status is "UNKNOWN" or "STALE");
        var requestIdleVisible = sources.Any(x => x.Status == "IDLE");
        var status = nodeDegraded || sourceUnknown ? "DEGRADED" : requestIdleVisible ? "IDLE" : "HEALTHY";
        var statusReason = status == "IDLE"
            ? "无新增业务请求：Agent IIS 游标为 0，IisTraffic 模块最近成功"
            : null;
        return Ok(new { status, statusReason, checkedAt = now, nodes, sources });
    }

    private sealed record SourceHealth(
        string Name, DateTime? Latest, double? AgeMinutes, string Status, int StaleAfterMinutes);

    /// <summary>
    /// 从一个小时桶直接拉齐容量、WFE、SQL、平台健康、慢请求和错误证据。
    /// 所有子查询都锁定在同一 UTC 小时，避免“图表上是一个小时、下钻却串到另一个窗口”。
    /// </summary>
    [HttpGet("drilldown")]
    public async Task<IActionResult> Drilldown(
        [FromQuery] DateTime bucketStart,
        [FromQuery] long[]? serverIds = null)
    {
        if (bucketStart == default) return BadRequest(new { message = "bucketStart 不能为空" });
        var start = new DateTime(bucketStart.Ticks - bucketStart.Ticks % TimeSpan.TicksPerHour,
            DateTimeKind.Utc);
        var end = start.AddHours(1);
        var ids = serverIds?.Distinct().ToList();
        bool InScope(long id) => ids is not { Count: > 0 } || ids.Contains(id);

        var capacityAll = await _db.CapacityHourlies.AsNoTracking()
            .Where(x => x.BucketStart == start).ToListAsync();
        var perfAll = await _db.ServerPerfHourlies.AsNoTracking()
            .Where(x => x.BucketStart == start).ToListAsync();
        var sqlAll = await _db.SqlPerfHourlies.AsNoTracking()
            .Where(x => x.BucketStart == start).ToListAsync();
        var healthAll = await _db.SharePointHealthHourlies.AsNoTracking()
            .Where(x => x.BucketStart == start).ToListAsync();
        var qualityAll = await _db.RequestQuality5mins.AsNoTracking()
            .Where(x => x.BucketStart >= start && x.BucketStart < end)
            .OrderByDescending(x => x.P95Ms).Take(100).ToListAsync();
        var ulsAll = await _db.UlsLogRaws.AsNoTracking()
            .Where(x => x.Timestamp >= start && x.Timestamp < end &&
                        (x.Level == "Unexpected" || x.Level == "High" || x.Level == "Critical"))
            .OrderByDescending(x => x.Timestamp).Take(50).ToListAsync();
        var eventAll = await _db.EventLogRaws.AsNoTracking()
            .Where(x => x.TimeCreated >= start && x.TimeCreated < end && x.Level <= 3)
            .OrderByDescending(x => x.TimeCreated).Take(50).ToListAsync();

        var capacity = capacityAll.Where(x => InScope(x.ServerId)).ToList();
        var perf = perfAll.Where(x => InScope(x.ServerId)).ToList();
        var sql = sqlAll.Where(x => InScope(x.SqlServerId)).ToList();
        var health = healthAll.Where(x => InScope(x.ServerId)).ToList();
        var quality = qualityAll.Where(x => InScope(x.ServerId)).ToList();
        var uls = ulsAll.Where(x => InScope(x.ServerId)).ToList();
        var events = eventAll.Where(x => InScope(x.ServerId)).ToList();
        var nodeIds = capacity.Select(x => x.ServerId)
            .Concat(perf.Select(x => x.ServerId))
            .Concat(sql.Select(x => x.SqlServerId))
            .Distinct().ToList();
        var nodes = await _db.ServerNodes.AsNoTracking()
            .Where(x => nodeIds.Count == 0 || nodeIds.Contains(x.Id))
            .Select(x => new { x.Id, x.ServerName, x.ServerRole, x.Status, x.LastHeartbeat })
            .ToListAsync();
        var names = nodes.ToDictionary(x => x.Id, x => x.ServerName);

        var slowRequests = quality
            .GroupBy(x => new { x.ServerId, x.RequestType })
            .Select(g => new
            {
                serverId = g.Key.ServerId,
                serverName = names.GetValueOrDefault(g.Key.ServerId, $"Server-{g.Key.ServerId}"),
                requestType = g.Key.RequestType,
                requestCount = g.Sum(x => x.DynamicRequestCount),
                p50Ms = g.Max(x => x.P50Ms),
                p75Ms = g.Max(x => x.P75Ms),
                p95Ms = g.Max(x => x.P95Ms),
                p99Ms = g.Max(x => x.P99Ms),
                slow1s = g.Sum(x => x.Slow1sCount),
                slow3s = g.Sum(x => x.Slow3sCount),
                slow5s = g.Sum(x => x.Slow5sCount),
                auth401 = g.Sum(x => x.Auth401Count)
            })
            .OrderByDescending(x => x.p95Ms).Take(30).ToList();

        var hasAny = capacity.Count + perf.Count + sql.Count + health.Count + slowRequests.Count + uls.Count + events.Count > 0;
        return Ok(new
        {
            bucketStart = start,
            bucketEnd = end,
            serverIds = ids,
            hasData = hasAny,
            capacity,
            serverPerf = perf,
            sqlPerf = sql,
            platformHealth = health,
            slowRequests,
            uls = uls.Select(x => new { x.ServerId, x.Timestamp, x.Level, x.Product, x.Category, x.Message, x.CorrelationId }),
            eventLog = events.Select(x => new { x.ServerId, x.TimeCreated, x.Level, x.Provider, x.EventId, x.Message }),
            nodes,
            links = new
            {
                slowRequests = "/iis",
                sql = "/sql",
                serverHealth = "/server-health",
                platformErrors = "/server-health",
                dataQuality = "/capacity",
                reports = "/reports"
            }
        });
    }

    /// <summary>原始容量明细：逐卷磁盘空间和 SQL 主机卷容量。</summary>
    [HttpGet("volume-details")]
    public async Task<IActionResult> VolumeDetails(
        [FromQuery] int withinHours = 24, [FromQuery] long[]? serverIds = null)
    {
        var hours = Math.Clamp(withinHours, 1, 720);
        var since = DateTime.UtcNow.AddHours(-hours);
        var query = _db.ServerPerfDetails.AsNoTracking().Where(x => x.CollectTime >= since);
        if (serverIds is { Length: > 0 })
        {
            var ids = serverIds.ToList();
            query = query.Where(x => ids.Contains(x.ServerId));
        }
        var wfe = await query.OrderByDescending(x => x.CollectTime).Take(500).ToListAsync();
        var sqlQuery = _db.SqlPerfs.AsNoTracking().Where(x => x.CollectTime >= since &&
                                                             x.VolumeMetricsJson != null);
        if (serverIds is { Length: > 0 })
        {
            var ids = serverIds.ToList();
            sqlQuery = sqlQuery.Where(x => ids.Contains(x.SqlServerId));
        }
        var sql = await sqlQuery.OrderByDescending(x => x.CollectTime).Take(500).ToListAsync();
        return Ok(new
        {
            since, until = DateTime.UtcNow,
            wfe = wfe.Select(x => new
            {
                x.ServerId, x.CollectTime,
                volumes = ParseJson(x.DiskVolumesJson)
            }),
            sql = sql.Select(x => new
            {
                x.SqlServerId, x.CollectTime,
                x.HostCpuPercent, x.PhysicalMemoryMb, x.AvailablePhysicalMemoryMb,
                volumes = ParseJson(x.VolumeMetricsJson)
            })
        });
    }

    private static object? ParseJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<JsonElement>(json); }
        catch { return null; }
    }

    /// <summary>
    /// 容量公式的可审计输入输出。这里只做筛查，不把历史外推伪造成压测结论。
    /// </summary>
    [HttpGet("estimate")]
    public async Task<IActionResult> Estimate(
        [FromQuery] int currentUsers = 20000,
        [FromQuery] int? additionalUsers = null,
        [FromQuery] int? targetUsers = null,
        [FromQuery] string targetMode = "additional",
        [FromQuery] string userBasis = "registered",
        [FromQuery] double safetyMargin = 1.2,
        [FromQuery] int withinHours = 720,
        [FromQuery] int minimumBaselineDays = 7,
        [FromQuery] int minimumObservedPeakUsers = 20,
        [FromQuery] long? environmentId = null,
        [FromQuery] long[]? serverIds = null)
    {
        var requestedUsers = additionalUsers ?? targetUsers ?? 5000;
        if (currentUsers <= 0 || requestedUsers <= 0)
            return BadRequest(new { message = "currentUsers 和 additionalUsers/targetUsers 必须大于 0" });
        if (!string.Equals(targetMode, "additional", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(targetMode, "total", StringComparison.OrdinalIgnoreCase))
            return BadRequest(new { message = "targetMode 只能是 additional 或 total" });
        if (string.Equals(targetMode, "total", StringComparison.OrdinalIgnoreCase) && requestedUsers < currentUsers)
            return BadRequest(new { message = "targetMode=total 时，total 目标不能小于当前用户数；若 5000 表示新增人数，请使用 targetMode=additional" });
        safetyMargin = Math.Clamp(safetyMargin, 1d, 2d);
        var hours = Math.Clamp(withinHours, 1, 2160);
        var since = DateTime.UtcNow.AddHours(-hours);
        var capacityRows = await _db.CapacityHourlies.AsNoTracking()
            .Where(x => x.BucketStart >= since)
            .ToListAsync();
        var perfRows = await _db.ServerPerfHourlies.AsNoTracking()
            .Where(x => x.BucketStart >= since)
            .ToListAsync();
        var sqlPerfRows = await _db.SqlPerfHourlies.AsNoTracking()
            .Where(x => x.BucketStart >= since)
            .ToListAsync();
        var healthRows = await _db.SharePointHealthHourlies.AsNoTracking()
            .Where(x => x.BucketStart >= since)
            .ToListAsync();
        if (environmentId.HasValue)
        {
            var environmentServerIds = await _db.ServerNodes.AsNoTracking()
                .Where(x => x.EnvironmentId == environmentId.Value)
                .Select(x => x.Id)
                .ToListAsync();
            if (environmentServerIds.Count == 0)
                return NotFound(new { message = "指定环境没有服务器节点", environmentId });
            capacityRows = capacityRows.Where(x => environmentServerIds.Contains(x.ServerId)).ToList();
            perfRows = perfRows.Where(x => environmentServerIds.Contains(x.ServerId)).ToList();
            sqlPerfRows = sqlPerfRows.Where(x => environmentServerIds.Contains(x.SqlServerId)).ToList();
            healthRows = healthRows.Where(x => environmentServerIds.Contains(x.ServerId)).ToList();
        }
        if (serverIds is { Length: > 0 })
        {
            var scopedIds = serverIds.Distinct().ToList();
            capacityRows = capacityRows.Where(x => scopedIds.Contains(x.ServerId)).ToList();
            perfRows = perfRows.Where(x => scopedIds.Contains(x.ServerId)).ToList();
            sqlPerfRows = sqlPerfRows.Where(x => scopedIds.Contains(x.SqlServerId)).ToList();
            healthRows = healthRows.Where(x => scopedIds.Contains(x.ServerId)).ToList();
        }
        var loadTestWindows = await _db.LoadTestRuns.AsNoTracking()
            .Where(x => x.StartedUtc != null && (x.FinishedUtc == null || x.FinishedUtc >= since))
            .Select(x => new { x.StartedUtc, x.FinishedUtc })
            .ToListAsync();
        bool IsLoadTestHour(DateTime bucket)
        {
            var end = bucket.AddHours(1);
            return loadTestWindows.Any(x =>
            {
                var start = x.StartedUtc!.Value;
                var finish = x.FinishedUtc ?? start.AddMinutes(5);
                return start < end && finish > bucket;
            });
        }
        var excludedLoadTestHours = capacityRows.Select(x => x.BucketStart).Distinct().Count(IsLoadTestHour);
        capacityRows = capacityRows.Where(x => !IsLoadTestHour(x.BucketStart)).ToList();
        perfRows = perfRows.Where(x => !IsLoadTestHour(x.BucketStart)).ToList();
        sqlPerfRows = sqlPerfRows.Where(x => !IsLoadTestHour(x.BucketStart)).ToList();
        var result = CapacityScreeningCalculator.Calculate(
            new CapacityScreeningCalculator.Options(
                currentUsers,
                requestedUsers,
                targetMode,
                userBasis,
                safetyMargin,
                Math.Clamp(minimumBaselineDays, 1, 28),
                Math.Clamp(minimumObservedPeakUsers, 1, 10000),
                DateTime.UtcNow),
            capacityRows,
            perfRows,
            sqlPerfRows,
            healthRows,
            excludedLoadTestHours);
        return Ok(result);
    }
}
