using Monitoring.Infrastructure.Entities;

namespace Monitoring.Api.Services;

/// <summary>
/// 容量筛查的纯计算部分。输入是小时表和用户口径，不访问数据库，便于用真实测试数据
/// 和边界样本验证公式。筛查结论永远不替代负载测试。
/// </summary>
public static class CapacityScreeningCalculator
{
    public sealed record Options(
        int CurrentUsers,
        int AdditionalUsers,
        string TargetMode,
        string UserBasis,
        double SafetyMargin,
        int MinimumBaselineDays,
        int MinimumObservedPeakUsers,
        DateTime NowUtc);

    public sealed record ResourcePressure(
        string Layer,
        string Metric,
        decimal Pressure,
        decimal SafeLimit,
        decimal PressureRatio,
        long? SafeUsers,
        bool IsLimiting);

    public sealed record GrowthProjection(
        string Status,
        string? Model,
        double GrowthPerDay,
        double LinearDays,
        double ExponentialDays,
        double? DaysToLimit,
        DateTime? ProjectedLimitDate,
        int DailySamples,
        string? Reason);

    public sealed record Result(
        string Status,
        string ReasonCode,
        string Reason,
        string TargetMode,
        string UserBasis,
        int CurrentUsers,
        int AdditionalUsers,
        int TargetTotalUsers,
        int ObservedPeakUsers,
        decimal ObservedPeakRps,
        double? QPerUserRps,
        double? ConcurrencyRatio,
        int? TargetConcurrentUsers,
        decimal? TargetRps,
        DateTime? ObservedBucket,
        DateTime? LatestBucket,
        int BaselineHours,
        int BaselineDaysWithData,
        double CoveragePercent,
        int PerfHours,
        int PerfServers,
        int SqlPerfHours,
        long? SafeTotalUsers,
        long? AdditionalUserHeadroom,
        string? LimitingLayer,
        IReadOnlyList<ResourcePressure> Resources,
        GrowthProjection Growth,
        string Confidence,
        IReadOnlyList<string> ConfidenceReasons,
        int ExcludedLoadTestHours,
        string Note);

    public static Result Calculate(
        Options options,
        IReadOnlyCollection<CapacityHourly> capacityRows,
        IReadOnlyCollection<ServerPerfHourly> perfRows,
        IReadOnlyCollection<SqlPerfHourly>? sqlPerfRows = null,
        IReadOnlyCollection<SharePointHealthHourly>? healthRows = null,
        int excludedLoadTestHours = 0)
    {
        var targetMode = NormalizeTargetMode(options.TargetMode);
        var userBasis = NormalizeUserBasis(options.UserBasis);
        var targetTotal = targetMode == "total"
            ? options.AdditionalUsers
            : options.CurrentUsers + options.AdditionalUsers;
        var actualAdditional = Math.Max(0, targetTotal - options.CurrentUsers);

        var buckets = capacityRows
            .GroupBy(x => x.BucketStart)
            .Select(g => new
            {
                BucketStart = g.Key,
                PeakUsers = g.Sum(x => x.PeakActiveUsers5m),
                PeakRps = g.Sum(x => x.PeakRps),
                HasTraffic = g.Any(x => x.RequestCount > 0)
            })
            .OrderBy(x => x.BucketStart)
            .ToList();

        var dataHours = buckets.Count(x => x.HasTraffic);
        var firstBucket = buckets.FirstOrDefault()?.BucketStart;
        var latestBucket = buckets.LastOrDefault()?.BucketStart;
        var spanHours = firstBucket.HasValue && latestBucket.HasValue
            ? Math.Max(1, (int)Math.Ceiling((latestBucket.Value - firstBucket.Value).TotalHours) + 1)
            : 0;
        var coverage = spanHours > 0 ? Math.Round(dataHours * 100d / spanHours, 1) : 0;
        var daysWithData = buckets
            .Where(x => x.HasTraffic)
            .Select(x => x.BucketStart.Date)
            .Distinct()
            .Count();

        var peakBucket = buckets
            .Where(x => x.HasTraffic && x.PeakUsers > 0)
            .OrderByDescending(x => x.PeakUsers)
            .ThenByDescending(x => x.PeakRps)
            .FirstOrDefault();
        var observedPeakUsers = peakBucket?.PeakUsers ?? 0;
        var observedPeakRps = peakBucket?.PeakRps ?? 0;
        var q = observedPeakUsers > 0 ? (double)observedPeakRps / observedPeakUsers : 0;
        var k = observedPeakUsers > 0 ? (double)observedPeakUsers / options.CurrentUsers : 0;
        var targetConcurrent = userBasis == "peak_concurrent"
            ? targetTotal
            : (int)Math.Round(targetTotal * k, MidpointRounding.AwayFromZero);
        var targetRps = (decimal)Math.Round(targetConcurrent * q * options.SafetyMargin, 3);

        var resourceBaseline = BuildResourceResult(options, perfRows, sqlPerfRows ?? Array.Empty<SqlPerfHourly>());
        var latestHealth = healthRows?.OrderByDescending(x => x.BucketStart).FirstOrDefault();
        var resources = resourceBaseline.Resources;
        var limiting = resources.Where(x => x.SafeUsers.HasValue)
            .OrderBy(x => x.SafeUsers)
            .ThenBy(x => x.PressureRatio)
            .FirstOrDefault();
        var safeUsers = limiting?.SafeUsers;
        var headroom = safeUsers.HasValue
            ? Math.Max(0, safeUsers.Value - options.CurrentUsers)
            : (long?)null;

        var growth = BuildGrowthProjection(options, buckets
            .Where(x => x.HasTraffic)
            .Select(x => (x.BucketStart, x.PeakUsers))
            .ToList(), safeUsers);

        var reasons = new List<string>();
        var minDays = Math.Clamp(options.MinimumBaselineDays, 1, 28);
        var minPeak = Math.Max(1, options.MinimumObservedPeakUsers);
        if (dataHours == 0)
            reasons.Add("没有带流量的容量小时样本");
        if (spanHours < minDays * 24)
            reasons.Add($"历史跨度 {spanHours} 小时，少于要求的 {minDays} 天");
        if (coverage < 50)
            reasons.Add($"小时覆盖率 {coverage:0.0}%，低于 50%");
        if (observedPeakUsers < minPeak)
            reasons.Add($"峰值仅 {observedPeakUsers} 人，低于最低样本 {minPeak} 人");
        if (latestBucket.HasValue && (options.NowUtc - latestBucket.Value).TotalHours > 3)
            reasons.Add($"最新容量桶已过期 {(options.NowUtc - latestBucket.Value).TotalHours:0.0} 小时");
        if (resourceBaseline.PerfHours == 0)
            reasons.Add("没有可用于资源限制判断的性能小时数据");
        if (resourceBaseline.SqlPerfHours == 0)
            reasons.Add("没有 SQL CPU/缓存/连接性能小时数据");
        if (latestHealth?.Status == "DEGRADED")
            reasons.Add("SharePoint 平台健康为 DEGRADED：" + (latestHealth.Reason ?? "见健康快照"));

        if (userBasis == "peak_concurrent")
        {
            var pressureRatio = observedPeakUsers / (double)Math.Max(1, options.CurrentUsers);
            if (pressureRatio is < 0.5 or > 1.5)
                reasons.Add($"当前峰值并发 {observedPeakUsers} 与申报并发 {options.CurrentUsers} 不匹配");
        }
        else
        {
            var concurrencyRatio = observedPeakUsers / (double)Math.Max(1, options.CurrentUsers);
            if (concurrencyRatio < 0.002)
                reasons.Add($"峰值并发比例 {concurrencyRatio:P2} 过低，数据可能不是当前 2 万用户基线");
        }

        if (reasons.Count > 0)
        {
            return new Result(
                "UNKNOWN",
                "INSUFFICIENT_BASELINE",
                string.Join("；", reasons),
                targetMode,
                userBasis,
                options.CurrentUsers,
                actualAdditional,
                targetTotal,
                observedPeakUsers,
                observedPeakRps,
                null,
                null,
                null,
                null,
                peakBucket?.BucketStart,
                latestBucket,
                dataHours,
                daysWithData,
                coverage,
                resourceBaseline.PerfHours,
                resourceBaseline.PerfServers,
                resourceBaseline.SqlPerfHours,
                null,
                null,
                null,
                resources,
                growth,
                "Low",
                reasons,
                excludedLoadTestHours,
                "样本不足，不输出 2,000/5,000 人承载结论；先完成 7 天以上（目标 28 天）连续采集。");
        }

        var confidenceReasons = new List<string>();
        var confidence = "Low";
        if (spanHours >= 14 * 24 && coverage >= 70 &&
            resourceBaseline.PerfHours >= 14 * 24 && resourceBaseline.SqlPerfHours >= 14 * 24)
        {
            confidence = "Medium";
            confidenceReasons.Add("至少 14 天连续小时样本且资源数据覆盖达到 70%");
        }
        else
        {
            confidenceReasons.Add("7 天最低样本已满足，但不足 14 天/70% 覆盖，置信度为 Low");
        }
        confidenceReasons.Add("未归档 2,000/5,000 人负载测试与 N-1 结果，最高只能到 Medium");

        var atRisk = (headroom.HasValue && actualAdditional > headroom.Value) ||
                     latestHealth?.Status == "DEGRADED";
        var status = atRisk ? "AT_RISK" : "SCREENING_ONLY";
        var reasonText = limiting == null
            ? "存在历史样本，但当前资源指标不足以计算限制层"
            : atRisk
                ? $"按历史负载线性筛查，余量 {headroom:N0} 人，低于新增目标 {actualAdditional:N0} 人；限制层为 {limiting.Layer}"
                : $"按历史负载线性筛查，尚余约 {headroom:N0} 人；限制层为 {limiting.Layer}，仍需压测确认";

        return new Result(
            status,
            limiting == null ? "RESOURCE_BASELINE_MISSING" : atRisk ? "TARGET_EXCEEDS_SCREENED_HEADROOM" : "SCREENING_ONLY",
            reasonText,
            targetMode,
            userBasis,
            options.CurrentUsers,
            actualAdditional,
            targetTotal,
            observedPeakUsers,
            observedPeakRps,
            Math.Round(q, 6),
            Math.Round(k, 6),
            targetConcurrent,
            targetRps,
            peakBucket?.BucketStart,
            latestBucket,
            dataHours,
            daysWithData,
            coverage,
            resourceBaseline.PerfHours,
            resourceBaseline.PerfServers,
            resourceBaseline.SqlPerfHours,
            safeUsers,
            headroom,
            limiting?.Layer,
            resources,
            growth,
            confidence,
            confidenceReasons,
            excludedLoadTestHours,
            "这是基于历史小时样本和线性资源压力的筛查值，不能替代 2,000/5,000 人 60 分钟负载测试、N-1 和 24 小时 soak。");
    }

    private static (IReadOnlyList<ResourcePressure> Resources, int PerfHours, int PerfServers, int SqlPerfHours) BuildResourceResult(
        Options options, IReadOnlyCollection<ServerPerfHourly> perfRows, IReadOnlyCollection<SqlPerfHourly> sqlPerfRows)
    {
        var result = new List<ResourcePressure>();
        var sqlPerfHours = sqlPerfRows.Select(x => new { x.SqlServerId, x.BucketStart }).Distinct().Count();
        if (perfRows.Count == 0) return (result, 0, 0, sqlPerfHours);

        var perfHours = perfRows.Select(x => new { x.ServerId, x.BucketStart }).Distinct().Count();
        var perfServers = perfRows.Select(x => x.ServerId).Distinct().Count();
        var cpu = perfRows.Max(x => x.CpuP95);
        var queue = perfRows.Max(x => x.ProcessorQueueP95);
        var availableMemory = perfRows.Min(x => x.MemoryAvailableAvgPercent);
        var freeDisk = perfRows.Min(x => x.DiskFreeMinPercent);
        var aspQueue = perfRows.Max(x => x.AspnetRequestsQueuedP95);
        var aspWait = perfRows.Max(x => x.AspnetRequestWaitMsP95);
        var diskRead = perfRows.Where(x => x.DiskReadLatencyMsP95.HasValue).Select(x => x.DiskReadLatencyMsP95!.Value).DefaultIfEmpty(0).Max();
        var diskWrite = perfRows.Where(x => x.DiskWriteLatencyMsP95.HasValue).Select(x => x.DiskWriteLatencyMsP95!.Value).DefaultIfEmpty(0).Max();
        var nic = perfRows.Where(x => x.NicUtilizationPercentP95.HasValue).Select(x => x.NicUtilizationPercentP95!.Value).DefaultIfEmpty(0).Max();
        var w3wpCpu = perfRows.Where(x => x.W3wpCpuPercentP95.HasValue).Select(x => x.W3wpCpuPercentP95!.Value).DefaultIfEmpty(0).Max();
        var gc = perfRows.Where(x => x.GcTimePercentP95.HasValue).Select(x => x.GcTimePercentP95!.Value).DefaultIfEmpty(0).Max();

        Add("WFE", "CPU P95", cpu, 60m);
        Add("WFE", "Processor Queue P95", queue, 2m);
        Add("WFE", "Memory Pressure", 100m - availableMemory, 80m);
        Add("WFE", "Disk Pressure", 100m - freeDisk, 80m);
        Add("IIS", "ASP.NET Queue P95", aspQueue, 10m);
        Add("IIS", "Request Wait P95 ms", aspWait, 1000m);
        Add("WFE", "Disk Read Latency P95 ms", diskRead, 20m);
        Add("WFE", "Disk Write Latency P95 ms", diskWrite, 20m);
        Add("WFE", "NIC Utilization P95 %", nic, 50m);
        Add("W3WP", "Worker CPU P95 %", w3wpCpu, 60m);
        Add("W3WP", "GC Time P95 %", gc, 10m);
        var sqlCpu = sqlPerfRows.Where(x => x.CpuP95.HasValue).Select(x => x.CpuP95!.Value).DefaultIfEmpty(0).Max();
        Add("SQL", "CPU P95 %", sqlCpu, 70m);

        var minSafe = result.Where(x => x.SafeUsers.HasValue).MinBy(x => x.SafeUsers);
        return (result.Select(x => x with { IsLimiting = minSafe != null && x.Layer == minSafe.Layer && x.Metric == minSafe.Metric }).ToList(),
            perfHours, perfServers, sqlPerfHours);

        void Add(string layer, string metric, decimal value, decimal limit)
        {
            var pressure = Math.Max(0, value);
            var ratio = limit > 0 ? pressure / limit : 0;
            long? safe = pressure <= 0
                ? null
                : (long)Math.Floor(options.CurrentUsers * (double)(limit / pressure) / options.SafetyMargin);
            result.Add(new ResourcePressure(layer, metric, Math.Round(pressure, 2), limit,
                Math.Round(ratio, 4), safe, false));
        }
    }

    private static GrowthProjection BuildGrowthProjection(
        Options options, IReadOnlyList<(DateTime BucketStart, int PeakUsers)> hourly, long? safeUsers)
    {
        var daily = hourly
            .GroupBy(x => x.BucketStart.Date)
            .Select(g => new { Day = g.Key, Peak = g.Max(x => x.PeakUsers) })
            .OrderBy(x => x.Day)
            .ToList();
        if (daily.Count < 5 || !safeUsers.HasValue)
        {
            return new GrowthProjection("UNKNOWN", null, 0, 0, 0, null, null, daily.Count,
                "不足 5 个日峰值样本或安全容量不可计算");
        }

        var basePeak = daily.Max(x => x.Peak);
        if (basePeak <= 0)
            return new GrowthProjection("UNKNOWN", null, 0, 0, 0, null, null, daily.Count, "日峰值为 0");

        var x0 = daily[0].Day;
        var xs = daily.Select(x => (x.Day - x0).TotalDays).ToArray();
        var ys = daily.Select(x => x.Peak * (double)options.CurrentUsers / basePeak).ToArray();
        var linearSlope = Slope(xs, ys);
        var logYs = ys.Select(y => Math.Log(Math.Max(1, y))).ToArray();
        var logSlope = Slope(xs, logYs);
        var currentEquivalent = ys[^1];

        var linearDays = linearSlope > 0 && safeUsers.Value > currentEquivalent
            ? (safeUsers.Value - currentEquivalent) / linearSlope
            : double.PositiveInfinity;
        var expDays = logSlope > 0 && safeUsers.Value > currentEquivalent
            ? Math.Log(safeUsers.Value / currentEquivalent) / logSlope
            : double.PositiveInfinity;
        var finiteDays = new[] { linearDays, expDays }.Where(double.IsFinite).DefaultIfEmpty(double.PositiveInfinity).Min();
        if (!double.IsFinite(finiteDays) || finiteDays < 0)
            return new GrowthProjection("NO_UPWARD_TREND", null, Math.Round(linearSlope, 3), 0, 0,
                null, null, daily.Count, "最近日峰值没有可见上升趋势，不能推算耗尽日期");

        var model = Math.Abs(expDays - finiteDays) < 0.0001 ? "exponential" : "linear";
        var days = Math.Min(finiteDays, 36500);
        return new GrowthProjection("PROJECTED", model, Math.Round(linearSlope, 3),
            Math.Round(linearDays, 1), Math.Round(expDays, 1), Math.Round(days, 1),
            options.NowUtc.AddDays(days), daily.Count, null);
    }

    private static double Slope(double[] xs, double[] ys)
    {
        var meanX = xs.Average();
        var meanY = ys.Average();
        var numerator = xs.Zip(ys, (x, y) => (x - meanX) * (y - meanY)).Sum();
        var denominator = xs.Sum(x => (x - meanX) * (x - meanX));
        return denominator <= 0 ? 0 : numerator / denominator;
    }

    private static string NormalizeTargetMode(string? value)
        => string.Equals(value, "total", StringComparison.OrdinalIgnoreCase) ? "total" : "additional";

    private static string NormalizeUserBasis(string? value)
        => value?.Trim().ToLowerInvariant() switch
        {
            "dau" => "dau",
            "peak_concurrent" or "concurrent" or "peak" => "peak_concurrent",
            _ => "registered"
        };
}
