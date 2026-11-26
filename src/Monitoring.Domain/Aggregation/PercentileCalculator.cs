using Monitoring.Domain.Enums;

namespace Monitoring.Domain.Aggregation;

/// <summary>分位计算结果。字段对应 request_5min_summary 的 avg_ms/p95_ms/p99_ms/max_ms。</summary>
public readonly record struct PercentileResult(
    int Count,
    double AvgMs,
    int P50Ms,
    int P75Ms,
    int P95Ms,
    int P99Ms,
    int MaxMs,
    PercentileQuality Quality);

/// <summary>
/// P95/P99 分位计算。对应设计文档 10.1。
/// 精确路径：窗口内原始明细升序排序，nearest-rank 取 Ceiling(count * p) 位置。
/// 当单组请求量超过上限（默认 10 万）时切换为直方图近似并标记 Approximate。
/// </summary>
public sealed class PercentileCalculator
{
    public const int DefaultApproximateThreshold = 100_000;

    public PercentileResult Compute(IReadOnlyList<int> samples, int approximateThreshold = DefaultApproximateThreshold)
    {
        if (samples is null || samples.Count == 0)
            return new PercentileResult(0, 0, 0, 0, 0, 0, 0, PercentileQuality.Exact);

        var count = samples.Count;

        if (count > approximateThreshold)
        {
            var histogram = new LatencyHistogram();
            foreach (var s in samples) histogram.Add(s);
            return histogram.ToResult();
        }

        var arr = new int[count];
        for (var i = 0; i < count; i++) arr[i] = samples[i];
        Array.Sort(arr);

        long sum = 0;
        foreach (var v in arr) sum += v;

        return new PercentileResult(
            count,
            Math.Round((double)sum / count, 2),
            ValueAtRank(arr, 0.50),
            ValueAtRank(arr, 0.75),
            ValueAtRank(arr, 0.95),
            ValueAtRank(arr, 0.99),
            arr[count - 1],
            PercentileQuality.Exact);
    }

    /// <summary>nearest-rank：rank = Ceiling(count * p)，1-based，clamp 到 [1, count]。</summary>
    internal static int ValueAtRank(int[] sortedAscending, double percentile)
    {
        var n = sortedAscending.Length;
        if (n == 0) return 0;
        var rank = (int)Math.Ceiling(n * percentile);
        if (rank < 1) rank = 1;
        if (rank > n) rank = n;
        return sortedAscending[rank - 1];
    }
}

/// <summary>
/// 延迟直方图，用于超大窗口的近似分位与流式聚合。
/// 固定 25ms 桶宽覆盖 0..60s，加 1 个溢出桶；avg/max 精确跟踪，仅 p95/p99 用桶上界近似。
/// </summary>
public sealed class LatencyHistogram
{
    private const int BinWidthMs = 25;
    private const int BinCount = 60_000 / BinWidthMs; // 2400 桶覆盖 0..60s
    private readonly long[] _bins = new long[BinCount + 1]; // 末桶为溢出桶
    private long _count;
    private long _sum;
    private int _max;

    public void Add(int ms)
    {
        if (ms < 0) ms = 0;
        var idx = ms / BinWidthMs;
        if (idx >= BinCount) idx = BinCount; // 溢出桶
        _bins[idx]++;
        _count++;
        _sum += ms;
        if (ms > _max) _max = ms;
    }

    public PercentileResult ToResult()
    {
        if (_count == 0) return new PercentileResult(0, 0, 0, 0, 0, 0, 0, PercentileQuality.Approximate);
        return new PercentileResult(
            (int)Math.Min(_count, int.MaxValue),
            Math.Round((double)_sum / _count, 2),
            PercentileAtBin(0.50),
            PercentileAtBin(0.75),
            PercentileAtBin(0.95),
            PercentileAtBin(0.99),
            _max,
            PercentileQuality.Approximate);
    }

    private int PercentileAtBin(double percentile)
    {
        var targetRank = (long)Math.Ceiling(_count * percentile);
        if (targetRank < 1) targetRank = 1;

        long cumulative = 0;
        for (var i = 0; i < _bins.Length; i++)
        {
            cumulative += _bins[i];
            if (cumulative >= targetRank)
            {
                if (i >= BinCount) return _max;        // 溢出桶返回精确最大值
                return (i + 1) * BinWidthMs;           // 桶上界
            }
        }
        return _max;
    }
}
