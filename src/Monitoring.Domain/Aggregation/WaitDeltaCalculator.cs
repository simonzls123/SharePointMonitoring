namespace Monitoring.Domain.Aggregation;

/// <summary>
/// 一次 Wait Stats 采集样本（来自 sys.dm_os_wait_stats，累计值）。
/// </summary>
public readonly record struct WaitStatsSample(
    string WaitType,
    long WaitingTasksCount,
    long WaitTimeMs,
    long SignalWaitTimeMs);

/// <summary>Wait Stats 增量结果。对应 sql_wait_delta_5min。</summary>
public readonly record struct WaitDeltaResult(
    string WaitType,
    long WaitingTasksDelta,
    long WaitTimeMsDelta,
    long SignalWaitTimeMsDelta,
    bool ResetDetected);

/// <summary>
/// SQL Wait Stats 增量计算。对应设计文档 10.4 / 7.3.7。
/// 累计值做 delta；本次小于上次说明 SQL 重启或计数器重置，识别并以当前值为增量重置基线。
/// </summary>
public sealed class WaitDeltaCalculator
{
    /// <summary>
    /// 计算增量。previous 为同一 SQL Server 上一次累计快照（wait_type -> sample）。
    /// </summary>
    public IReadOnlyList<WaitDeltaResult> ComputeDeltas(
        IReadOnlyList<WaitStatsSample> current,
        IReadOnlyDictionary<string, WaitStatsSample>? previous)
    {
        if (current is null || current.Count == 0) return Array.Empty<WaitDeltaResult>();

        var globalReset = DetectGlobalReset(current, previous);
        var results = new List<WaitDeltaResult>(current.Count);

        foreach (var cur in current)
        {
            if (previous is null || !previous.TryGetValue(cur.WaitType, out var prev))
            {
                // 首次采集：增量即当前累计值
                results.Add(new WaitDeltaResult(cur.WaitType, cur.WaitingTasksCount, cur.WaitTimeMs, cur.SignalWaitTimeMs, ResetDetected: false));
                continue;
            }

            var reset = globalReset || cur.WaitTimeMs < prev.WaitTimeMs || cur.WaitingTasksCount < prev.WaitingTasksCount;
            if (reset)
            {
                // 重启/重置：基线归零，当前值即增量
                results.Add(new WaitDeltaResult(cur.WaitType, cur.WaitingTasksCount, cur.WaitTimeMs, cur.SignalWaitTimeMs, ResetDetected: true));
            }
            else
            {
                results.Add(new WaitDeltaResult(
                    cur.WaitType,
                    cur.WaitingTasksCount - prev.WaitingTasksCount,
                    cur.WaitTimeMs - prev.WaitTimeMs,
                    cur.SignalWaitTimeMs - prev.SignalWaitTimeMs,
                    ResetDetected: false));
            }
        }

        return results;
    }

    /// <summary>
    /// 全局重置检测：当前总 wait_time_ms 明显小于上次，判定 SQL 重启/计数器重置。
    /// </summary>
    internal static bool DetectGlobalReset(
        IReadOnlyList<WaitStatsSample> current,
        IReadOnlyDictionary<string, WaitStatsSample>? previous)
    {
        if (previous is null || previous.Count == 0) return false;

        long curTotal = 0;
        long prevTotalForMatched = 0;
        foreach (var cur in current)
        {
            curTotal += cur.WaitTimeMs;
            if (previous.TryGetValue(cur.WaitType, out var prev))
                prevTotalForMatched += prev.WaitTimeMs;
        }

        return curTotal < prevTotalForMatched;
    }

    /// <summary>按 wait_time_ms 增量降序取 TopN（展示用）。</summary>
    public static IReadOnlyList<WaitDeltaResult> TopByWaitTime(IReadOnlyList<WaitDeltaResult> deltas, int topN)
        => deltas.OrderByDescending(d => d.WaitTimeMsDelta).Take(topN).ToList();
}
