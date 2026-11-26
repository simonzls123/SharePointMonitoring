using Microsoft.EntityFrameworkCore;
using Monitoring.Infrastructure;
using Monitoring.Infrastructure.Entities;

namespace Monitoring.Api.Services;

/// <summary>容量月报/季报：同日历区间对比、资源上限、增长趋势和可用性证据。</summary>
public sealed class CapacityReportService
{
    private readonly MonitoringDbContext _db;
    public CapacityReportService(MonitoringDbContext db) => _db = db;

    public async Task<CapacityReportResult> BuildAsync(
        DateTime endUtc,
        string period,
        int currentUsers,
        int additionalUsers,
        string targetMode,
        string userBasis,
        double safetyMargin,
        long? environmentId,
        long[]? serverIds,
        CancellationToken ct = default)
    {
        var end = endUtc.Date.AddDays(1);
        var normalizedPeriod = string.Equals(period, "quarter", StringComparison.OrdinalIgnoreCase)
            ? "quarter" : "month";
        var start = normalizedPeriod == "quarter"
            ? new DateTime(end.Year, ((end.Month - 1) / 3) * 3 + 1, 1, 0, 0, 0, DateTimeKind.Utc)
            : new DateTime(end.Year, end.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        var span = end - start;
        var previousStart = start - span;
        var baselineStart = end.AddDays(-28);

        var nodeQuery = _db.ServerNodes.AsNoTracking();
        if (environmentId.HasValue) nodeQuery = nodeQuery.Where(x => x.EnvironmentId == environmentId.Value);
        if (serverIds is { Length: > 0 })
        {
            var ids = serverIds.ToList();
            nodeQuery = nodeQuery.Where(x => ids.Contains(x.Id));
        }
        var nodeIds = await nodeQuery.Select(x => x.Id).ToListAsync(ct);
        var scoped = nodeIds.Count > 0;

        IQueryable<CapacityHourly> Capacity() => _db.CapacityHourlies.AsNoTracking()
            .Where(x => x.BucketStart >= previousStart && x.BucketStart < end);
        IQueryable<ServerPerfHourly> Perf() => _db.ServerPerfHourlies.AsNoTracking()
            .Where(x => x.BucketStart >= previousStart && x.BucketStart < end);
        IQueryable<SqlPerfHourly> SqlPerf() => _db.SqlPerfHourlies.AsNoTracking()
            .Where(x => x.BucketStart >= previousStart && x.BucketStart < end);
        IQueryable<SharePointHealthHourly> Health() => _db.SharePointHealthHourlies.AsNoTracking()
            .Where(x => x.BucketStart >= previousStart && x.BucketStart < end);
        var allCapacity = scoped ? await Capacity().Where(x => nodeIds.Contains(x.ServerId)).ToListAsync(ct)
            : await Capacity().ToListAsync(ct);
        var allPerf = scoped ? await Perf().Where(x => nodeIds.Contains(x.ServerId)).ToListAsync(ct)
            : await Perf().ToListAsync(ct);
        var allSql = scoped ? await SqlPerf().Where(x => nodeIds.Contains(x.SqlServerId)).ToListAsync(ct)
            : await SqlPerf().ToListAsync(ct);
        var allHealth = scoped ? await Health().Where(x => nodeIds.Contains(x.ServerId)).ToListAsync(ct)
            : await Health().ToListAsync(ct);

        var currentCapacity = allCapacity.Where(x => x.BucketStart >= start).ToList();
        var previousCapacity = allCapacity.Where(x => x.BucketStart < start).ToList();
        var currentPerf = allPerf.Where(x => x.BucketStart >= start).ToList();
        var previousPerf = allPerf.Where(x => x.BucketStart < start).ToList();
        var currentSql = allSql.Where(x => x.BucketStart >= start).ToList();
        var previousSql = allSql.Where(x => x.BucketStart < start).ToList();
        var currentHealth = allHealth.Where(x => x.BucketStart >= start).ToList();

        var currentMetrics = Metrics(currentCapacity, currentPerf, currentSql, currentHealth);
        var previousMetrics = Metrics(previousCapacity, previousPerf, previousSql, allHealth.Where(x => x.BucketStart < start).ToList());

        var baselineCapacity = scoped
            ? await _db.CapacityHourlies.AsNoTracking()
                .Where(x => x.BucketStart >= baselineStart && x.BucketStart < end && nodeIds.Contains(x.ServerId)).ToListAsync(ct)
            : await _db.CapacityHourlies.AsNoTracking()
                .Where(x => x.BucketStart >= baselineStart && x.BucketStart < end).ToListAsync(ct);
        var baselinePerf = scoped
            ? await _db.ServerPerfHourlies.AsNoTracking()
                .Where(x => x.BucketStart >= baselineStart && x.BucketStart < end && nodeIds.Contains(x.ServerId)).ToListAsync(ct)
            : await _db.ServerPerfHourlies.AsNoTracking()
                .Where(x => x.BucketStart >= baselineStart && x.BucketStart < end).ToListAsync(ct);
        var baselineSql = scoped
            ? await _db.SqlPerfHourlies.AsNoTracking()
                .Where(x => x.BucketStart >= baselineStart && x.BucketStart < end && nodeIds.Contains(x.SqlServerId)).ToListAsync(ct)
            : await _db.SqlPerfHourlies.AsNoTracking()
                .Where(x => x.BucketStart >= baselineStart && x.BucketStart < end).ToListAsync(ct);
        var estimate = CapacityScreeningCalculator.Calculate(
            new CapacityScreeningCalculator.Options(currentUsers, additionalUsers, targetMode,
                userBasis, safetyMargin, 7, 20, DateTime.UtcNow),
            baselineCapacity, baselinePerf, baselineSql);

        var changeQuery = _db.CapacityChangeEvents.AsNoTracking()
            .Where(x => x.OccurredUtc >= start && x.OccurredUtc < end);
        if (environmentId.HasValue)
            changeQuery = changeQuery.Where(x => x.EnvironmentId == null || x.EnvironmentId == environmentId.Value);
        var changes = await changeQuery.OrderBy(x => x.OccurredUtc).Take(500).ToListAsync(ct);

        var probeQuery = _db.AvailabilityProbeResults.AsNoTracking()
            .Where(x => x.StartedUtc >= start && x.StartedUtc < end);
        var probes = await probeQuery.ToListAsync(ct);
        var probeTargets = await _db.AvailabilityProbeTargets.AsNoTracking()
            .ToDictionaryAsync(x => x.Id, x => x.Name, ct);
        var probeSummary = probes.GroupBy(x => x.TargetId).Select(g => new
        {
            targetId = g.Key,
            targetName = probeTargets.GetValueOrDefault(g.Key, $"Target-{g.Key}"),
            checks = g.Count(),
            failures = g.Count(x => !x.Success),
            successRate = g.Count() == 0 ? 0 : Math.Round(g.Count(x => x.Success) * 100d / g.Count(), 2),
            p95TtfbMs = Percentile(g.Where(x => x.TtfbMs.HasValue).Select(x => x.TtfbMs!.Value).ToList(), 0.95)
        }).ToList();

        var daily = DailyTrend(currentCapacity);
        var resources = estimate.Resources.Select(x => new[]
        {
            x.Layer, x.Metric, x.Pressure.ToString("N2"), x.SafeLimit.ToString("N2"),
            x.SafeUsers?.ToString("N0") ?? "不可算", x.IsLimiting ? "是" : ""
        }).ToList();
        var comparisonRows = ComparisonRows(currentMetrics, previousMetrics);
        var conclusion = estimate.Status == "UNKNOWN"
            ? $"不可签发容量承诺。{estimate.Reason}"
            : $"{estimate.Status}：按历史线性筛查，尚余 {estimate.AdditionalUserHeadroom:N0} 人；限制层为 {estimate.LimitingLayer}。该结论仍需同场景压测确认。";

        var sections = new List<ReportSection>
        {
            new("容量结论", estimate.Note, new[]
            {
                new ReportTable("目标与余量", new[] { "指标", "值" }, new[]
                {
                    new[] { "筛查状态", estimate.Status },
                    new[] { "结论", conclusion },
                    new[] { "当前用户口径", estimate.CurrentUsers.ToString("N0") },
                    new[] { "新增目标", estimate.AdditionalUsers.ToString("N0") },
                    new[] { "目标总用户", estimate.TargetTotalUsers.ToString("N0") },
                    new[] { "历史峰值 5 分钟用户", estimate.ObservedPeakUsers.ToString("N0") },
                    new[] { "历史峰值 RPS", estimate.ObservedPeakRps.ToString("N3") },
                    new[] { "安全余量人数", estimate.AdditionalUserHeadroom?.ToString("N0") ?? "不可算" },
                    new[] { "限制层", estimate.LimitingLayer ?? "不可判定" },
                    new[] { "置信度", estimate.Confidence }
                }),
                new ReportTable("各层压力", new[] { "层", "指标", "压力", "安全阈值", "可承载用户", "限制层" }, resources)
            }),
            new("本期与上期", "环比使用同一日历长度区间；当前期未完整结束时不要将下降直接解释为容量改善。", new[]
            {
                new ReportTable("关键指标", new[] { "指标", "本期", "上期", "变化" }, comparisonRows)
            }),
            new("用户、RPS 与资源趋势", null, new[]
            {
                new ReportTable("日峰值", new[] { "日期", "峰值用户", "峰值 RPS", "最大 P95ms", "5xx" }, daily)
            }),
            new("变更与可用性", "变更与异常只做时间关联，不能直接认定因果。", new[]
            {
                new ReportTable("变更记录", new[] { "UTC", "类型", "标题", "负责人", "影响服务器" },
                    changes.Select(x => new[] { x.OccurredUtc.ToString("yyyy-MM-dd HH:mm"), x.ChangeType, x.Title, x.Owner ?? "", x.AffectedServers ?? "" }).ToList()),
                new ReportTable("合成探针", new[] { "目标", "检查次数", "失败", "成功率%", "TTFB P95ms" },
                    probeSummary.Select(x => new[] { x.targetName, x.checks.ToString(), x.failures.ToString(), x.successRate.ToString("N2"), x.p95TtfbMs?.ToString() ?? "—" }).ToList())
            })
        };
        var periodName = normalizedPeriod == "quarter" ? "季度" : "月度";
        var document = new ReportDocument(
            $"SharePoint 容量{periodName}报告",
            $"{start:yyyy-MM-dd} 至 {end.AddDays(-1):yyyy-MM-dd}（UTC）",
            conclusion, DateTime.UtcNow, sections,
            new Dictionary<string, string>
            {
                ["当前用户"] = currentUsers.ToString("N0"),
                ["新增目标"] = additionalUsers.ToString("N0"),
                ["筛查置信度"] = estimate.Confidence
            });
        return new CapacityReportResult(
            document, new
            {
                period = normalizedPeriod,
                startUtc = start,
                endUtc = end.AddDays(-1),
                current = currentMetrics,
                previous = previousMetrics,
                comparisonRows,
                daily,
                estimate,
                resourcePressure = estimate.Resources,
                growth = estimate.Growth,
                changes,
                probes = probeSummary
            });
    }

    private static object Metrics(
        IReadOnlyCollection<CapacityHourly> capacity,
        IReadOnlyCollection<ServerPerfHourly> perf,
        IReadOnlyCollection<SqlPerfHourly> sql,
        IReadOnlyCollection<SharePointHealthHourly> health)
    {
        var buckets = capacity.GroupBy(x => x.BucketStart).Select(g => new
        {
            Bucket = g.Key,
            Users = g.Sum(x => (long)x.PeakActiveUsers5m),
            Rps = g.Sum(x => x.PeakRps),
            P95 = g.Max(x => x.P95Ms),
            Requests = g.Sum(x => x.RequestCount),
            Errors = g.Sum(x => x.Error5xxCount),
            Status503 = g.Sum(x => x.Status503Count)
        }).ToList();
        return new
        {
            bucketCount = buckets.Count,
            peakUsers = buckets.Count == 0 ? 0 : buckets.Max(x => x.Users),
            peakRps = buckets.Count == 0 ? 0 : buckets.Max(x => x.Rps),
            p95Ms = buckets.Count == 0 ? 0 : buckets.Max(x => x.P95),
            errorRate = buckets.Sum(x => x.Requests) == 0 ? 0d
                : Math.Round(buckets.Sum(x => x.Errors) * 100d / buckets.Sum(x => x.Requests), 2),
            status503 = buckets.Sum(x => x.Status503),
            wfeCpuP95 = perf.Count == 0 ? (decimal?)null : perf.Max(x => x.CpuP95),
            wfeMemoryAvailableMin = perf.Count == 0 ? (decimal?)null : perf.Min(x => x.MemoryAvailableAvgPercent),
            diskFreeMin = perf.Count == 0 ? (decimal?)null : perf.Min(x => x.DiskFreeMinPercent),
            nicP95 = perf.Where(x => x.NicUtilizationPercentP95.HasValue)
                .Select(x => x.NicUtilizationPercentP95!.Value).DefaultIfEmpty().Max(),
            sqlCpuP95 = sql.Where(x => x.CpuP95.HasValue).Select(x => x.CpuP95!.Value).DefaultIfEmpty().Max(),
            sqlHostCpuP95 = sql.Where(x => x.HostCpuP95.HasValue).Select(x => x.HostCpuP95!.Value).DefaultIfEmpty().Max(),
            degradedHours = health.Count(x => x.Status == "DEGRADED"),
            healthUnknownHours = health.Count(x => x.Status == "UNKNOWN")
        };
    }

    private static List<string[]> ComparisonRows(object current, object previous)
    {
        static string Read(object value, string name, string format = "N2", string suffix = "")
        {
            var p = value.GetType().GetProperty(name);
            var v = p?.GetValue(value);
            if (v == null) return "—";
            return Convert.ToDecimal(v).ToString(format) + suffix;
        }
        static string Delta(object c, object p, string name, string suffix = "")
        {
            var cp = c.GetType().GetProperty(name)?.GetValue(c);
            var pp = p.GetType().GetProperty(name)?.GetValue(p);
            if (cp == null || pp == null) return "—";
            var delta = Convert.ToDecimal(cp) - Convert.ToDecimal(pp);
            return (delta >= 0 ? "+" : "") + delta.ToString("N2") + suffix;
        }
        var keys = new (string Key, string Label, string Suffix)[]
        {
            ("peakUsers", "峰值 5 分钟用户", " 人"),
            ("peakRps", "峰值动态 RPS", ""),
            ("p95Ms", "最大 P95", " ms"),
            ("errorRate", "5xx 错误率", " %"),
            ("status503", "503 请求", ""),
            ("wfeCpuP95", "WFE CPU P95", " %"),
            ("sqlCpuP95", "SQL CPU P95", " %"),
            ("nicP95", "NIC P95", " %"),
            ("degradedHours", "平台降级小时", " h")
        };
        return keys.Select(k => new[]
        {
            k.Label, Read(current, k.Key, "N2", k.Suffix), Read(previous, k.Key, "N2", k.Suffix),
            Delta(current, previous, k.Key, k.Suffix)
        }).ToList();
    }

    private static List<string[]> DailyTrend(IReadOnlyCollection<CapacityHourly> rows)
        => rows.GroupBy(x => x.BucketStart.Date).OrderBy(x => x.Key).Select(g => new[]
        {
            g.Key.ToString("yyyy-MM-dd"),
            g.GroupBy(x => x.BucketStart).Max(h => h.Sum(x => (long)x.PeakActiveUsers5m)).ToString("N0"),
            g.GroupBy(x => x.BucketStart).Max(h => h.Sum(x => x.PeakRps)).ToString("N3"),
            g.Max(x => x.P95Ms).ToString("N0"),
            g.Sum(x => x.Error5xxCount).ToString("N0")
        }).ToList();

    private static int? Percentile(IReadOnlyCollection<int> input, double p)
    {
        if (input.Count == 0) return null;
        var values = input.OrderBy(x => x).ToList();
        var rank = (int)Math.Ceiling(values.Count * p);
        return values[Math.Clamp(rank - 1, 0, values.Count - 1)];
    }
}

public sealed record CapacityReportResult(ReportDocument Document, object Data);
