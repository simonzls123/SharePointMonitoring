using Microsoft.EntityFrameworkCore;
using Monitoring.Infrastructure;
using Monitoring.Infrastructure.Entities;

namespace Monitoring.Worker.Jobs;

/// <summary>
/// 生成 SharePoint 平台小时健康快照。当前实现从已采集的真实 EventLog、ULS、
/// Windows 服务和应用池状态派生，缺失源数据时返回 UNKNOWN，不把“没有错误”当成健康。
/// </summary>
public sealed class SharePointHealthHourlyJob
{
    public async Task<int> RunAsync(
        MonitoringDbContext db,
        DateTime nowUtc,
        CancellationToken ct = default,
        int lookbackHours = 26)
    {
        var since = FloorHour(nowUtc.AddHours(-lookbackHours));
        var serverRows = await db.ServerNodes.AsNoTracking()
            .Where(x => x.ServerRole == "WFE" || x.ServerRole == "APP")
            .Select(x => new { x.Id, x.ServerName, x.MachineName }).ToListAsync(ct);
        var servers = serverRows.Select(x => x.Id).ToList();
        if (servers.Count == 0) return 0;

        var events = await db.EventLogRaws.AsNoTracking()
            .Where(x => x.TimeCreated >= since)
            .Select(x => new { x.ServerId, x.TimeCreated, x.Provider, x.Message })
            .ToListAsync(ct);
        var uls = await db.UlsLogRaws.AsNoTracking()
            .Where(x => x.Timestamp >= since &&
                        (x.Level == "Unexpected" || x.Level == "High" || x.Level == "Critical"))
            .Select(x => new { x.ServerId, x.Timestamp, x.Level })
            .ToListAsync(ct);
        var services = await db.WindowsServiceStatuses.AsNoTracking()
            .Where(x => x.CollectTime >= since)
            .Select(x => new { x.ServerId, x.CollectTime, x.ServiceName, x.Status })
            .ToListAsync(ct);
        var pools = await db.AppPoolStatuses.AsNoTracking()
            .Where(x => x.CollectTime >= since)
            .Select(x => new { x.ServerId, x.CollectTime, x.UnplannedRecycleCount24h })
            .ToListAsync(ct);
        var platformSnapshots = await db.SharePointHealthSnapshots.AsNoTracking()
            .Where(x => x.CollectedAtUtc >= since)
            .ToListAsync(ct);

        var rows = new List<SharePointHealthHourly>();
        var hours = Enumerable.Range(0, lookbackHours)
            .Select(i => since.AddHours(i))
            .Where(h => h < FloorHour(nowUtc));
        foreach (var serverId in servers)
        {
            var server = serverRows.First(x => x.Id == serverId);
            var machineName = string.IsNullOrWhiteSpace(server.MachineName) ? server.ServerName : server.MachineName;
            var serverSnapshots = platformSnapshots.Where(x =>
                x.ServerNodeId == serverId ||
                EqualsIgnoreCase(x.MachineName, machineName) ||
                EqualsIgnoreCase(x.MachineName, server.ServerName)).ToList();

            foreach (var hour in hours)
            {
                var end = hour.AddHours(1);
                var serverEvents = events.Where(x => x.ServerId == serverId && x.TimeCreated >= hour && x.TimeCreated < end).ToList();
                var om = serverSnapshots
                    .Where(x => x.CollectedAtUtc >= hour && x.CollectedAtUtc < end)
                    .OrderByDescending(x => x.CollectedAtUtc)
                    .FirstOrDefault();
                var healthCritical = om?.HealthAnalyzerCriticalCount
                    ?? serverEvents.Count(x => Contains(x.Message, "Health Analyzer") && IsCriticalText(x.Message));
                var healthWarning = om?.HealthAnalyzerWarningCount
                    ?? serverEvents.Count(x => Contains(x.Message, "Health Analyzer") && !IsCriticalText(x.Message));
                var timerFailures = om?.TimerJobFailureCount
                    ?? serverEvents.Count(x => Contains(x.Message, "Execute method of job definition"));
                var searchErrors = serverEvents.Count(x => Contains(x.Message, "Search") && IsCriticalText(x.Message));
                if (om?.SearchQueryErrorCount is > 0) searchErrors += om.SearchQueryErrorCount.Value;
                if (om?.SearchCrawlErrorCount is > 0) searchErrors += om.SearchCrawlErrorCount.Value;
                var ulsUnexpected = uls.Count(x => x.ServerId == serverId && x.Timestamp >= hour && x.Timestamp < end);
                var hourServices = services
                    .Where(x => x.ServerId == serverId && x.CollectTime >= hour && x.CollectTime < end)
                    .GroupBy(x => x.ServiceName, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.CollectTime).First().Status,
                        StringComparer.OrdinalIgnoreCase);
                var hourPools = pools.Where(x => x.ServerId == serverId && x.CollectTime >= hour && x.CollectTime < end)
                    .ToList();

                bool? wfeHealthy = null;
                if (hourServices.Count > 0)
                    wfeHealthy = Status(hourServices, "W3SVC") is "Running" && Status(hourServices, "SPTimerV4") is "Running";
                bool? searchHealthy = hourServices.Count > 0
                    ? IsRunningOptional(hourServices, "OSearch16")
                    : null;
                bool? cacheHealthy = hourServices.Count > 0
                    ? IsRunningOptional(hourServices, "AppFabricCachingService")
                    : null;
                if (om != null)
                {
                    wfeHealthy = MergeHealthy(wfeHealthy, om.WfeServiceHealthy);
                    searchHealthy = MergeHealthy(searchHealthy, om.SearchServiceHealthy);
                    cacheHealthy = MergeHealthy(cacheHealthy, om.DistributedCacheHealthy);
                }
                var recycleCount = hourPools.Count == 0 ? 0 : hourPools.Max(x => x.UnplannedRecycleCount24h);
                var hasAnySource = om != null || serverEvents.Count > 0 || ulsUnexpected > 0 ||
                                   hourServices.Count > 0 || hourPools.Count > 0;
                var degraded = healthCritical > 0 || timerFailures > 0 || searchErrors > 0 ||
                               wfeHealthy == false || searchHealthy == false || cacheHealthy == false ||
                               om?.OfficeOnlineHealthy == false ||
                               IsFailedCrawl(om?.SearchCrawlStatus);
                var status = !hasAnySource ? "UNKNOWN" : degraded ? "DEGRADED" : "HEALTHY";
                var reasons = new List<string>();
                if (healthCritical > 0) reasons.Add($"Health Analyzer Critical {healthCritical}" + (om == null ? "" : " (OM)"));
                if (timerFailures > 0) reasons.Add($"Timer Job 失败 {timerFailures}" + (om == null ? "" : " (OM)"));
                if (searchErrors > 0) reasons.Add($"Search 错误 {searchErrors}");
                if (wfeHealthy == false) reasons.Add("WFE/Timer 服务未运行" + (om == null ? "" : " (OM)"));
                if (searchHealthy == false) reasons.Add("Search 服务未运行" + (om == null ? "" : " (OM)"));
                if (cacheHealthy == false) reasons.Add("Distributed Cache 未运行" + (om == null ? "" : " (OM)"));
                if (om?.SearchCrawlStatus != null && IsFailedCrawl(om.SearchCrawlStatus))
                    reasons.Add("Search 爬网状态=" + om.SearchCrawlStatus);
                if (om?.SearchQueryErrorCount is > 0) reasons.Add($"Search 查询错误 {om.SearchQueryErrorCount}");
                if (om?.SearchCrawlErrorCount is > 0) reasons.Add($"Search 爬网错误 {om.SearchCrawlErrorCount}");
                if (om?.OfficeOnlineHealthy == false) reasons.Add("Office Online 服务异常: " + om.OfficeOnlineStatus);
                if (!hasAnySource) reasons.Add("小时窗口无可用平台健康数据");
                if (ulsUnexpected > 0) reasons.Add($"ULS Unexpected {ulsUnexpected}");
                if (om != null && !string.IsNullOrWhiteSpace(om.Reasons))
                    reasons.Add("OM " + om.Reasons);

                rows.Add(new SharePointHealthHourly
                {
                    BucketStart = hour,
                    ServerId = serverId,
                    HealthAnalyzerCriticalCount = healthCritical,
                    HealthAnalyzerWarningCount = healthWarning,
                    TimerJobFailureCount = timerFailures,
                    SearchErrorCount = searchErrors,
                    UlsUnexpectedCount = ulsUnexpected,
                    AppPoolUnplannedRecycleCount = recycleCount,
                    WfeServiceHealthy = wfeHealthy,
                    SearchServiceHealthy = searchHealthy,
                    DistributedCacheHealthy = cacheHealthy,
                    SearchCrawlStatus = om?.SearchCrawlStatus,
                    SearchCrawlDurationMinutes = om?.SearchCrawlDurationMinutes,
                    SearchQueryErrorCount = om?.SearchQueryErrorCount,
                    SearchCrawlErrorCount = om?.SearchCrawlErrorCount,
                    OfficeOnlineHealthy = om?.OfficeOnlineHealthy,
                    Status = status,
                    Reason = reasons.Count == 0 ? null : Truncate(string.Join("；", reasons), 500)
                });
            }
        }

        var existing = db.SharePointHealthHourlies.Where(x => x.BucketStart >= since);
        db.SharePointHealthHourlies.RemoveRange(existing);
        await db.SaveChangesAsync(ct);
        db.SharePointHealthHourlies.AddRange(rows);
        await db.SaveChangesAsync(ct);
        return rows.Count;
    }

    private static string? Status(IReadOnlyDictionary<string, string> services, string name)
        => services.TryGetValue(name, out var status) ? status : null;

    private static bool? IsRunningOptional(IReadOnlyDictionary<string, string> services, string name)
    {
        var status = Status(services, name);
        if (status is null or "NotInstalled") return null;
        return string.Equals(status, "Running", StringComparison.OrdinalIgnoreCase);
    }

    private static bool Contains(string? value, string term)
        => value?.Contains(term, StringComparison.OrdinalIgnoreCase) == true;

    private static bool IsCriticalText(string? message)
        => message?.Contains("critical", StringComparison.OrdinalIgnoreCase) == true ||
           message?.Contains("严重", StringComparison.OrdinalIgnoreCase) == true ||
           message?.Contains("Red", StringComparison.OrdinalIgnoreCase) == true;

    private static bool IsFailedCrawl(string? status)
        => !string.IsNullOrWhiteSpace(status) &&
           (status.Contains("Error", StringComparison.OrdinalIgnoreCase) ||
            status.Contains("Failed", StringComparison.OrdinalIgnoreCase) ||
            status.Contains("Paused", StringComparison.OrdinalIgnoreCase));

    private static bool EqualsIgnoreCase(string? left, string right)
        => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// A service is healthy only when neither source says it is down. Conflicting
    /// Search instance records (one Online, one Disabled) must not turn a stopped
    /// Windows service into green.
    /// </summary>
    private static bool? MergeHealthy(bool? serviceStatus, bool? omStatus)
    {
        if (serviceStatus == false || omStatus == false) return false;
        if (serviceStatus == true || omStatus == true) return true;
        return null;
    }

    private static string Truncate(string value, int max)
        => value.Length <= max ? value : value[..max];

    private static DateTime FloorHour(DateTime value)
        => new(value.Ticks - value.Ticks % TimeSpan.TicksPerHour, DateTimeKind.Utc);
}
