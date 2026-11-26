using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Monitoring.Infrastructure;

namespace Monitoring.Api.Controllers;

/// <summary>IIS 全量访问、用户排行和客户端工具行为分析。</summary>
[ApiController]
[Route("api/traffic")]
public sealed class TrafficController : ApiControllerBase
{
    private readonly MonitoringDbContext _db;

    public TrafficController(MonitoringDbContext db) => _db = db;

    [HttpGet("overview")]
    public async Task<IActionResult> Overview(
        [FromQuery] int withinMinutes = 4320,
        [FromQuery] long? siteId = null,
        [FromQuery] long? environmentId = null,
        [FromQuery] long? serverId = null)
    {
        var (since, _) = ResolveWindow(withinMinutes);
        var query = _db.IisUserActivities.AsNoTracking().Where(x => x.BucketStart >= since);
        if (siteId.HasValue) query = query.Where(x => x.SiteCollectionId == siteId);
        if (environmentId.HasValue) query = query.Where(x => x.EnvironmentId == environmentId);
        if (serverId.HasValue) query = query.Where(x => x.ServerId == serverId);
        // 访问总览只读取聚合结果和 5 分钟桶，不把整个时间窗的用户行为明细拉入 API 内存。
        var totals = await query.GroupBy(_ => 1)
            .Select(g => new
            {
                Total = g.Sum(x => x.RequestCount),
                Success = g.Sum(x => x.SuccessCount),
                Failure = g.Sum(x => x.FailureCount),
                Error4xx = g.Sum(x => x.Error4xxCount),
                Error5xx = g.Sum(x => x.Error5xxCount),
                WebDav = g.Sum(x => x.WebDavOperationCount),
                Writes = g.Sum(x => x.WriteOperationCount),
                BytesSent = g.Sum(x => x.BytesSent),
                BytesReceived = g.Sum(x => x.BytesReceived),
                AnonymousRequests = g.Sum(x => x.Username == "(anonymous)" ? x.RequestCount : 0)
            }).FirstOrDefaultAsync();
        var total = totals?.Total ?? 0;
        var success = totals?.Success ?? 0;
        var failure = totals?.Failure ?? 0;
        var namedUsers = await query
            .Where(x => x.Username != "(anonymous)")
            .Select(x => x.Username)
            .Distinct()
            .CountAsync();

        var timelineMinutes = withinMinutes <= 1440 ? 5 : 60;
        var timelineBuckets = await query.GroupBy(x => x.BucketStart)
            .Select(g => new
            {
                BucketStart = g.Key,
                Requests = g.Sum(x => x.RequestCount),
                Success = g.Sum(x => x.SuccessCount),
                Failures = g.Sum(x => x.FailureCount),
                WebDav = g.Sum(x => x.WebDavOperationCount),
                Writes = g.Sum(x => x.WriteOperationCount),
                BytesSent = g.Sum(x => x.BytesSent)
            })
            .OrderBy(x => x.BucketStart)
            .ToListAsync();
        var timeline = timelineBuckets.GroupBy(x => FloorTime(x.BucketStart, timelineMinutes))
            .OrderBy(x => x.Key)
            .Select(x => new
            {
                bucketStart = x.Key,
                requests = x.Sum(v => v.Requests),
                success = x.Sum(v => v.Success),
                failures = x.Sum(v => v.Failures),
                webDavOperations = x.Sum(v => v.WebDav),
                writeOperations = x.Sum(v => v.Writes),
                bytesSent = x.Sum(v => v.BytesSent)
            }).ToList();

        var byAction = await query.GroupBy(x => x.ActionGroup)
            .Select(g => new { action = g.Key, requests = g.Sum(x => x.RequestCount), failures = g.Sum(x => x.FailureCount) })
            .OrderByDescending(x => x.requests)
            .ToListAsync();
        var clientTotals = await query.GroupBy(x => x.ClientFamily)
            .Select(g => new { clientFamily = g.Key, requests = g.Sum(x => x.RequestCount) })
            .OrderByDescending(x => x.requests)
            .ToListAsync();
        var clientUserPairs = await query
            .Where(x => x.Username != "(anonymous)")
            .Select(x => new { x.ClientFamily, x.Username })
            .Distinct()
            .ToListAsync();
        var clientUsers = clientUserPairs
            .GroupBy(x => x.ClientFamily)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
        var byClient = clientTotals
            .Select(x => new { x.clientFamily, x.requests, users = clientUsers.GetValueOrDefault(x.clientFamily) })
            .ToList();

        return Ok(new
        {
            since,
            until = DateTime.UtcNow,
            totalRequests = total,
            successRequests = success,
            failureRequests = failure,
            successRate = total == 0 ? 0 : Math.Round(success * 100d / total, 2),
            error4xx = totals?.Error4xx ?? 0,
            error5xx = totals?.Error5xx ?? 0,
            webDavOperations = totals?.WebDav ?? 0,
            writeOperations = totals?.Writes ?? 0,
            bytesSent = totals?.BytesSent ?? 0,
            bytesReceived = totals?.BytesReceived ?? 0,
            distinctUsers = namedUsers,
            anonymousRequests = totals?.AnonymousRequests ?? 0,
            timeline,
            byAction,
            byClient
        });
    }

    [HttpGet("top-users")]
    public async Task<IActionResult> TopUsers(
        [FromQuery] int withinMinutes = 4320, [FromQuery] long? siteId = null,
        [FromQuery] long? environmentId = null, [FromQuery] long? serverId = null,
        [FromQuery] int top = 20, [FromQuery] string sort = "requests", [FromQuery] string? keyword = null)
    {
        top = Math.Clamp(top, 1, 200);
        var (since, _) = ResolveWindow(withinMinutes);
        var query = _db.IisUserActivities.AsNoTracking().Where(x => x.BucketStart >= since);
        if (siteId.HasValue) query = query.Where(x => x.SiteCollectionId == siteId);
        if (environmentId.HasValue) query = query.Where(x => x.EnvironmentId == environmentId);
        if (serverId.HasValue) query = query.Where(x => x.ServerId == serverId);
        if (!string.IsNullOrWhiteSpace(keyword)) query = query.Where(x => x.Username.Contains(keyword));

        // R3：聚合由 EF 翻译为 SQL GROUP BY（PRD 13.3 禁止大表全量 ToList 后内存聚合）；
        // 分组后结果集远小于明细行数，top N 排序在内存完成（注释更正：并非全部在 SQL）。
        var groupedList = await query
            .GroupBy(x => x.Username)
            .Select(g => new TopUserRow
            {
                Username = g.Key,
                RequestCount = g.Sum(x => x.RequestCount),
                SuccessCount = g.Sum(x => x.SuccessCount),
                FailureCount = g.Sum(x => x.FailureCount),
                Error4xxCount = g.Sum(x => x.Error4xxCount),
                Error5xxCount = g.Sum(x => x.Error5xxCount),
                WebDavOperationCount = g.Sum(x => x.WebDavOperationCount),
                WriteOperationCount = g.Sum(x => x.WriteOperationCount),
                DistinctUriCountApprox = g.Sum(x => x.DistinctUriCount),
                BytesSent = g.Sum(x => x.BytesSent),
                BytesReceived = g.Sum(x => x.BytesReceived),
                FirstSeenUtc = g.Min(x => x.FirstSeenUtc),
                LastSeenUtc = g.Max(x => x.LastSeenUtc)
                // SiteCount 由下方明细查询补充（SQLite 不支持谓词 Count 的 GroupBy 翻译）
            })
            .ToListAsync();

        var grouped = groupedList.AsEnumerable();
        grouped = sort.ToLowerInvariant() switch
        {
            "bytes" => grouped.OrderByDescending(x => x.BytesSent),
            "failures" => grouped.OrderByDescending(x => x.FailureCount),
            "writes" => grouped.OrderByDescending(x => x.WriteOperationCount),
            _ => grouped.OrderByDescending(x => x.RequestCount)
        };
        var items = grouped.Take(top).ToList();
        var totalUsers = groupedList.Count;

        // 补充 top N 用户的 ClientFamilies/ClientIps/SiteCount：
        // 拉取 top N 用户的明细行（无 GroupBy，SQLite/SQL Server 均可翻译），内存分组。
        if (items.Count > 0)
        {
            var names = items.Select(x => x.Username).ToList();
            var details = await query
                .Where(x => names.Contains(x.Username))
                .Select(x => new { x.Username, x.SiteCollectionId, x.ClientFamily, x.ClientIp })
                .ToListAsync();
            var detailMap = details
                .GroupBy(d => d.Username, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
            foreach (var item in items)
            {
                if (detailMap.TryGetValue(item.Username, out var rows))
                {
                    item.ClientFamilies = rows.Select(r => r.ClientFamily).Where(f => f != null)
                        .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
                    item.ClientIps = rows.Select(r => r.ClientIp).Where(ip => ip != null)
                        .Distinct(StringComparer.OrdinalIgnoreCase).Take(10).ToArray();
                    item.SiteCount = rows.Where(r => r.SiteCollectionId.HasValue)
                        .Select(r => r.SiteCollectionId).Distinct().Count();
                }
            }
        }
        return Ok(new { since, totalUsers, items });
    }

    [HttpGet("tool-activity")]
    public async Task<IActionResult> ToolActivity(
        [FromQuery] int withinMinutes = 4320, [FromQuery] long? siteId = null,
        [FromQuery] long? environmentId = null, [FromQuery] long? serverId = null,
        [FromQuery] bool suspiciousOnly = false, [FromQuery] int top = 100)
    {
        top = Math.Clamp(top, 1, 500);
        var (since, _) = ResolveWindow(withinMinutes);
        var query = _db.IisUserActivities.AsNoTracking().Where(x => x.BucketStart >= since &&
            (x.IsWebDav || x.IsAutomation || x.ClientFamily != "Browser" && x.ClientFamily != "Unknown"));
        if (siteId.HasValue) query = query.Where(x => x.SiteCollectionId == siteId);
        if (environmentId.HasValue) query = query.Where(x => x.EnvironmentId == environmentId);
        if (serverId.HasValue) query = query.Where(x => x.ServerId == serverId);
        var rows = await query.ToListAsync();
        var siteNames = await _db.SiteCollections.AsNoTracking().ToDictionaryAsync(x => x.Id, x => x.Url);

        var items = rows.GroupBy(x => (x.Username, x.SiteCollectionId, x.ClientFamily))
            .Select(group => BuildToolActivity(group, siteNames))
            .Where(x => !suspiciousOnly || x.Suspicious)
            .OrderByDescending(x => x.RiskRank)
            .ThenByDescending(x => x.MaxRequests10m)
            .Take(top)
            .ToList();
        return Ok(new { since, total = items.Count, thresholds = BulkThresholds.Value, items });
    }

    private static ToolActivityRow BuildToolActivity(
        IGrouping<(string Username, long? SiteCollectionId, string ClientFamily), Monitoring.Infrastructure.Entities.IisUserActivity5min> group,
        IReadOnlyDictionary<long, string> siteNames)
    {
        var windows = group.GroupBy(x => FloorTime(x.BucketStart, 10)).Select(x => new
        {
            Requests = x.Sum(v => v.RequestCount),
            Writes = x.Sum(v => v.WriteOperationCount),
            WebDav = x.Sum(v => v.WebDavOperationCount),
            Bytes = x.Sum(v => v.BytesSent)
        }).ToList();
        var maxRequests = windows.Count == 0 ? 0 : windows.Max(x => x.Requests);
        var maxWrites = windows.Count == 0 ? 0 : windows.Max(x => x.Writes);
        var maxWebDav = windows.Count == 0 ? 0 : windows.Max(x => x.WebDav);
        var maxBytes = windows.Count == 0 ? 0 : windows.Max(x => x.Bytes);
        var reasons = new List<string>();
        if (maxWebDav >= BulkThresholds.Value.WebDavYellow) reasons.Add($"WebDAV 10分钟 {maxWebDav:N0} 次");
        if (maxWrites >= BulkThresholds.Value.WriteYellow) reasons.Add($"写操作 10分钟 {maxWrites:N0} 次");
        if (group.Any(x => x.IsAutomation) && maxRequests >= BulkThresholds.Value.AutomationYellow) reasons.Add($"自动化请求 10分钟 {maxRequests:N0} 次");
        if (maxBytes >= BulkThresholds.Value.DownloadBytesYellow) reasons.Add($"下行流量 10分钟 {FormatBytes(maxBytes)}");
        var red = maxWebDav >= BulkThresholds.Value.WebDavRed || maxWrites >= BulkThresholds.Value.WriteRed ||
                  maxRequests >= BulkThresholds.Value.AutomationRed || maxBytes >= BulkThresholds.Value.DownloadBytesRed;
        var key = group.Key;
        long? siteCollectionId = key.SiteCollectionId;
        return new ToolActivityRow
        {
            Username = key.Username,
            SiteCollectionId = siteCollectionId,
            SiteUrl = siteCollectionId.HasValue && siteNames.TryGetValue(siteCollectionId.Value, out var siteUrl) ? siteUrl : null,
            ClientFamily = key.ClientFamily,
            IsWebDav = group.Any(x => x.IsWebDav),
            IsAutomation = group.Any(x => x.IsAutomation),
            RequestCount = group.Sum(x => x.RequestCount),
            WebDavOperationCount = group.Sum(x => x.WebDavOperationCount),
            WriteOperationCount = group.Sum(x => x.WriteOperationCount),
            FailureCount = group.Sum(x => x.FailureCount),
            DistinctUriCountApprox = group.Sum(x => x.DistinctUriCount),
            BytesSent = group.Sum(x => x.BytesSent),
            MaxRequests10m = maxRequests,
            MaxWrites10m = maxWrites,
            MaxWebDav10m = maxWebDav,
            MaxBytesSent10m = maxBytes,
            FirstSeenUtc = group.Min(x => x.FirstSeenUtc),
            LastSeenUtc = group.Max(x => x.LastSeenUtc),
            Suspicious = reasons.Count > 0,
            RiskLevel = red ? "Red" : reasons.Count > 0 ? "Yellow" : "Normal",
            RiskRank = red ? 2 : reasons.Count > 0 ? 1 : 0,
            Reasons = reasons.ToArray(),
            SampleUri = group.Select(x => x.SampleUri).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x)),
            SampleUserAgent = group.Select(x => x.SampleUserAgent).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x))
        };
    }

    private static readonly Lazy<BulkThresholdView> BulkThresholds = new(() => new BulkThresholdView());

    internal static (DateTime Since, int Minutes) ResolveWindow(int withinMinutes)
    {
        var minutes = Math.Clamp(withinMinutes, 1, 129600);
        return (DateTime.UtcNow.AddMinutes(-minutes), minutes);
    }

    internal static DateTime FloorTime(DateTime time, int minutes)
    {
        var ticks = TimeSpan.FromMinutes(minutes).Ticks;
        return new DateTime(time.Ticks - time.Ticks % ticks, time.Kind);
    }

    private static string FormatBytes(long bytes)
        => bytes >= 1_073_741_824 ? $"{bytes / 1_073_741_824d:N1} GB" : $"{bytes / 1_048_576d:N1} MB";
}

/// <summary>服务器性能、ULS、EventLog 和 IIS 错误的统一查询入口。</summary>
[ApiController]
[Route("api/server-health")]
public sealed class ServerHealthController : ApiControllerBase
{
    private readonly MonitoringDbContext _db;

    public ServerHealthController(MonitoringDbContext db) => _db = db;

    [HttpGet("performance")]
    public async Task<IActionResult> Performance([FromQuery] int withinMinutes = 1440, [FromQuery] long? serverId = null)
    {
        var (since, _) = TrafficController.ResolveWindow(withinMinutes);
        var query = _db.ServerPerfs.AsNoTracking().Where(x => x.CollectTime >= since);
        if (serverId.HasValue) query = query.Where(x => x.ServerId == serverId);
        var rows = await query.OrderBy(x => x.CollectTime).ToListAsync();
        var servers = await _db.ServerNodes.AsNoTracking().ToDictionaryAsync(x => x.Id, x => x.ServerName);

        var nowUtc = DateTime.UtcNow;
        var latest = rows.GroupBy(x => x.ServerId).Select(group =>
        {
            var row = group.OrderByDescending(x => x.CollectTime).First();
            // AC-13 修复：模块关闭/Agent 离线时最新样本可能是数小时前的旧数据，
            // 不能再显示为 Normal——超 5 分钟无新样本标记 Stale，页面显示"数据过期"。
            var stale = (nowUtc - row.CollectTime).TotalMinutes > 5;
            return new
            {
                row.ServerId,
                serverName = servers.GetValueOrDefault(row.ServerId, $"Server-{row.ServerId}"),
                row.CollectTime,
                lagSeconds = (int)(nowUtc - row.CollectTime).TotalSeconds,
                isStale = stale,
                row.CpuPercent,
                row.ProcessorQueueLength,
                row.MemoryAvailableMb,
                row.MemoryAvailablePercent,
                row.DiskFreePercentMin,
                row.IisCurrentConnections,
                row.AspnetRequestsQueued,
                row.AspnetRequestWaitTimeMs,
                status = stale ? "Stale" : PerformanceStatus(row)
            };
        }).OrderBy(x => x.serverName).ToList();

        var trend = rows.Select(row => new
        {
            row.ServerId,
            serverName = servers.GetValueOrDefault(row.ServerId, $"Server-{row.ServerId}"),
            row.CollectTime,
            row.CpuPercent,
            row.ProcessorQueueLength,
            row.MemoryAvailableMb,
            row.MemoryAvailablePercent,
            row.DiskFreePercentMin,
            row.IisCurrentConnections,
            row.AspnetRequestsQueued,
            row.AspnetRequestWaitTimeMs
        }).ToList();

        // 每台服务器取自己的最新批次，不能用一个全局 MAX(collect_time) 让晚到节点把其他节点挤掉。
        var poolLatest = await _db.AppPoolStatuses.AsNoTracking()
            .Where(x => !serverId.HasValue || x.ServerId == serverId)
            .GroupBy(x => x.ServerId)
            .Select(g => new { ServerId = g.Key, Latest = g.Max(x => x.CollectTime) })
            .ToListAsync();
        var appPools = new List<object>();
        foreach (var latestPool in poolLatest)
            appPools.AddRange((await _db.AppPoolStatuses.AsNoTracking()
                .Where(x => x.ServerId == latestPool.ServerId && x.CollectTime == latestPool.Latest)
                .Select(x => new { x.ServerId, x.Name, x.State, x.ProcessId, x.LastRecycleUtc, x.UnplannedRecycleCount24h })
                .ToListAsync()).Cast<object>());

        var serviceLatest = await _db.WindowsServiceStatuses.AsNoTracking()
            .Where(x => !serverId.HasValue || x.ServerId == serverId)
            .GroupBy(x => x.ServerId)
            .Select(g => new { ServerId = g.Key, Latest = g.Max(x => x.CollectTime) })
            .ToListAsync();
        var services = new List<object>();
        foreach (var latestService in serviceLatest)
            services.AddRange((await _db.WindowsServiceStatuses.AsNoTracking()
                .Where(x => x.ServerId == latestService.ServerId && x.CollectTime == latestService.Latest)
                .Select(x => new { x.ServerId, x.ServiceName, x.DisplayName, x.Status })
                .ToListAsync()).Cast<object>());

        return Ok(new { since, latest, trend, appPools, services });
    }

    [HttpGet("errors")]
    public async Task<IActionResult> Errors(
        [FromQuery] string source = "all", [FromQuery] int withinMinutes = 4320,
        [FromQuery] long? serverId = null, [FromQuery] long? siteId = null,
        [FromQuery] string? keyword = null, [FromQuery] bool includeMonitorable = false,
        [FromQuery] int page = 1, [FromQuery] int pageSize = 50)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 200);
        var fetch = page * pageSize;
        var (since, _) = TrafficController.ResolveWindow(withinMinutes);
        var normalizedSource = source.ToLowerInvariant();
        var servers = await _db.ServerNodes.AsNoTracking().ToDictionaryAsync(x => x.Id, x => x.ServerName);
        var details = new List<HealthErrorItem>();
        long iisDetailCount = 0, ulsRowCount = 0, ulsCount = 0, eventCount = 0;

        if (normalizedSource is "all" or "iis")
        {
            var query = _db.IisRequestRaws.AsNoTracking().Where(x => x.RequestTime >= since && x.StatusCode >= 400);
            if (serverId.HasValue) query = query.Where(x => x.ServerId == serverId);
            if (siteId.HasValue) query = query.Where(x => x.SiteCollectionId == siteId);
            if (!string.IsNullOrWhiteSpace(keyword)) query = query.Where(x => x.UriStem.Contains(keyword) || x.Username != null && x.Username.Contains(keyword));
            iisDetailCount = await query.LongCountAsync();
            var rows = await query.OrderByDescending(x => x.RequestTime).Take(fetch).ToListAsync();
            details.AddRange(rows.Select(x => new HealthErrorItem
            {
                Source = "IIS", Time = x.RequestTime, Severity = x.StatusCode >= 500 ? "Error" : "Warning",
                ServerId = x.ServerId, ServerName = servers.GetValueOrDefault(x.ServerId, $"Server-{x.ServerId}"),
                Title = $"HTTP {x.StatusCode} {x.CsMethod}", Detail = x.UriStem,
                Username = x.Username, Uri = x.UriStem, StatusCode = x.StatusCode, SiteCollectionId = x.SiteCollectionId
            }));
        }

        if (normalizedSource is "all" or "uls")
        {
            var query = _db.UlsLogRaws.AsNoTracking().Where(x => x.Timestamp >= since);
            // Monitorable 是 ULS 的健康/运行信息，不应默认计入“错误中心”；需要时仍可显式展开。
            if (!includeMonitorable) query = query.Where(x => x.Level != "Monitorable");
            if (serverId.HasValue) query = query.Where(x => x.ServerId == serverId);
            if (!string.IsNullOrWhiteSpace(keyword)) query = query.Where(x => x.Message != null && x.Message.Contains(keyword) || x.Category != null && x.Category.Contains(keyword));
            ulsRowCount = await query.LongCountAsync();
            ulsCount = await query.SumAsync(x => (long)x.OccurrenceCount);
            var rows = await query.OrderByDescending(x => x.Timestamp).Take(fetch).ToListAsync();
            details.AddRange(rows.Select(x => new HealthErrorItem
            {
                Source = "ULS", Time = x.Timestamp, Severity = NormalizeUlsSeverity(x.Level),
                ServerId = x.ServerId, ServerName = servers.GetValueOrDefault(x.ServerId, $"Server-{x.ServerId}"),
                Title = $"{x.Product ?? "SharePoint"} / {x.Category ?? "未分类"}", Detail = x.Message,
                CorrelationId = x.CorrelationId, OccurrenceCount = x.OccurrenceCount
            }));
        }

        if (normalizedSource is "all" or "eventlog" or "event")
        {
            var query = _db.EventLogRaws.AsNoTracking().Where(x => x.TimeCreated >= since);
            if (serverId.HasValue) query = query.Where(x => x.ServerId == serverId);
            if (!string.IsNullOrWhiteSpace(keyword)) query = query.Where(x => x.Message != null && x.Message.Contains(keyword) || x.Provider != null && x.Provider.Contains(keyword));
            eventCount = await query.LongCountAsync();
            var rows = await query.OrderByDescending(x => x.TimeCreated).Take(fetch).ToListAsync();
            details.AddRange(rows.Select(x => new HealthErrorItem
            {
                Source = "EventLog", Time = x.TimeCreated, Severity = x.Level == 1 ? "Critical" : x.Level == 2 ? "Error" : "Warning",
                ServerId = x.ServerId, ServerName = servers.GetValueOrDefault(x.ServerId, $"Server-{x.ServerId}"),
                Title = $"{x.LogName} / {x.Provider ?? "Unknown"} / Event {x.EventId}", Detail = x.Message,
                CorrelationId = x.CorrelationActivityId
            }));
        }

        var iisAggregate = _db.IisUserActivities.AsNoTracking().Where(x => x.BucketStart >= since);
        if (serverId.HasValue) iisAggregate = iisAggregate.Where(x => x.ServerId == serverId);
        if (siteId.HasValue) iisAggregate = iisAggregate.Where(x => x.SiteCollectionId == siteId);
        var iis4xx = normalizedSource is "all" or "iis" ? await iisAggregate.SumAsync(x => x.Error4xxCount) : 0;
        var iis5xx = normalizedSource is "all" or "iis" ? await iisAggregate.SumAsync(x => x.Error5xxCount) : 0;

        var ordered = details.OrderByDescending(x => x.Time).Skip((page - 1) * pageSize).Take(pageSize).ToList();
        return Ok(new
        {
            since,
            summary = new { iis4xx, iis5xx, iisDetailCount, ulsOccurrences = ulsCount, eventLogCount = eventCount },
            includeMonitorable,
            total = iisDetailCount + ulsRowCount + eventCount,
            page,
            pageSize,
            items = ordered
        });
    }

    private static string PerformanceStatus(Monitoring.Infrastructure.Entities.ServerPerf1min x)
    {
        if (x.CpuPercent >= 85 || x.MemoryAvailablePercent <= 10 || x.DiskFreePercentMin <= 10 || x.AspnetRequestsQueued >= 1000)
            return "Red";
        if (x.CpuPercent >= 70 || x.MemoryAvailablePercent <= 20 || x.DiskFreePercentMin <= 20 || x.AspnetRequestsQueued >= 100)
            return "Yellow";
        return "Normal";
    }

    private static string NormalizeUlsSeverity(string? level)
        => level?.ToLowerInvariant() switch
        {
            "unexpected" or "critical" => "Critical",
            "error" => "Error",
            "monitorable" => "Info",
            _ => "Warning"
        };
}

public sealed class TopUserRow
{
    public string Username { get; set; } = string.Empty;
    public long RequestCount { get; set; }
    public long SuccessCount { get; set; }
    public long FailureCount { get; set; }
    public long Error4xxCount { get; set; }
    public long Error5xxCount { get; set; }
    public long WebDavOperationCount { get; set; }
    public long WriteOperationCount { get; set; }
    public int DistinctUriCountApprox { get; set; }
    public long BytesSent { get; set; }
    public long BytesReceived { get; set; }
    public DateTime FirstSeenUtc { get; set; }
    public DateTime LastSeenUtc { get; set; }
    public string[] ClientFamilies { get; set; } = [];
    public string[] ClientIps { get; set; } = [];
    public int SiteCount { get; set; }
    public double FailureRate => RequestCount == 0 ? 0 : Math.Round(FailureCount * 100d / RequestCount, 2);
}

public sealed class ToolActivityRow
{
    public string Username { get; set; } = string.Empty;
    public long? SiteCollectionId { get; set; }
    public string? SiteUrl { get; set; }
    public string ClientFamily { get; set; } = string.Empty;
    public bool IsWebDav { get; set; }
    public bool IsAutomation { get; set; }
    public long RequestCount { get; set; }
    public long WebDavOperationCount { get; set; }
    public long WriteOperationCount { get; set; }
    public long FailureCount { get; set; }
    public int DistinctUriCountApprox { get; set; }
    public long BytesSent { get; set; }
    public long MaxRequests10m { get; set; }
    public long MaxWrites10m { get; set; }
    public long MaxWebDav10m { get; set; }
    public long MaxBytesSent10m { get; set; }
    public DateTime FirstSeenUtc { get; set; }
    public DateTime LastSeenUtc { get; set; }
    public bool Suspicious { get; set; }
    public string RiskLevel { get; set; } = "Normal";
    public int RiskRank { get; set; }
    public string[] Reasons { get; set; } = [];
    public string? SampleUri { get; set; }
    public string? SampleUserAgent { get; set; }
}

public sealed class BulkThresholdView
{
    public long WebDavYellow { get; } = 300;
    public long WebDavRed { get; } = 1000;
    public long WriteYellow { get; } = 30;
    public long WriteRed { get; } = 100;
    public long AutomationYellow { get; } = 500;
    public long AutomationRed { get; } = 2000;
    public long DownloadBytesYellow { get; } = 2L * 1024 * 1024 * 1024;
    public long DownloadBytesRed { get; } = 10L * 1024 * 1024 * 1024;
}

public sealed class HealthErrorItem
{
    public string Source { get; set; } = string.Empty;
    public DateTime Time { get; set; }
    public string Severity { get; set; } = string.Empty;
    public long ServerId { get; set; }
    public string ServerName { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string? Detail { get; set; }
    public string? Username { get; set; }
    public string? Uri { get; set; }
    public int? StatusCode { get; set; }
    public string? CorrelationId { get; set; }
    public long? SiteCollectionId { get; set; }
    public int OccurrenceCount { get; set; } = 1;
}
