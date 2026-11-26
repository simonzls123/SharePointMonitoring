using Monitoring.Domain.Enums;
using Monitoring.Domain.Models;

namespace Monitoring.Domain.Aggregation;

/// <summary>
/// 增量 5 分钟请求聚合器（Agent 侧"边采边聚"，设计文档 10.1 扩展）。
/// 与 RequestAggregator 口径一致，既可跨调用累积到窗口关闭，也可按可靠字节批次 flush 为 summary 分片。
/// 用途：正常请求在 Agent 直接聚合上报，不再逐条传输/入库——砍网络与中心写入吞吐。
/// 单个窗口可能跨文件/字节批次，故每次 flush 是一个幂等分片；中心按 batchId 去重后累加分片。
/// 请求数/错误数/字节数可精确累加，跨分片分位数为保守近似。
/// </summary>
public sealed class IncrementalRequestAggregator
{
    private static readonly long BucketTicks = TimeSpan.FromMinutes(5).Ticks;
    private readonly PercentileCalculator _percentile = new();
    private readonly long _serverId;
    private readonly long? _environmentId;
    private readonly Dictionary<AggKey, AggBucket> _buckets = new();

    public IncrementalRequestAggregator(long serverId, long? environmentId = null)
    {
        _serverId = serverId;
        _environmentId = environmentId;
    }

    /// <summary>累积一条请求到其所属 5 分钟窗口。</summary>
    public void Add(IisLogRecord r)
    {
        if (r is null) return;
        var classification = r.Classification ?? default;
        var key = new AggKey(FloorToBucket(r.RequestTimeUtc), r.WebApplicationId, r.SiteCollectionId, classification.Type);
        if (!_buckets.TryGetValue(key, out var bucket))
        {
            bucket = new AggBucket();
            _buckets[key] = bucket;
        }
        bucket.Add(r, classification);
    }

    /// <summary>
    /// 输出已完全关闭窗口（bucketStart + 5min ≤ now）的 summary 并从内存移除。
    /// 当前进行中的窗口保留继续累积。
    /// </summary>
    public IReadOnlyList<RequestSummary> FlushClosed(DateTime nowUtc)
    {
        var currentOpenStart = FloorToBucket(nowUtc); // 当前进行中窗口起点
        return FlushWhere(key => key.BucketStart < currentOpenStart);
    }

    /// <summary>
    /// 输出并清空全部窗口。高容量 Agent 每个可靠字节批次都作为一个幂等 summary 分片上报，
    /// 避免当前 5 分钟窗口长期滞留内存，或在窗口关闭前进程退出造成已推进游标的数据丢失。
    /// </summary>
    public IReadOnlyList<RequestSummary> FlushAll()
        => FlushWhere(static _ => true);

    private IReadOnlyList<RequestSummary> FlushWhere(Func<AggKey, bool> shouldFlush)
    {
        var result = new List<RequestSummary>();
        var done = new List<AggKey>();

        foreach (var (key, bucket) in _buckets)
        {
            if (!shouldFlush(key)) continue;
            var p = _percentile.Compute(bucket.LatenciesForPercentile);
            result.Add(new RequestSummary
            {
                BucketStart = key.BucketStart,
                EnvironmentId = _environmentId,
                ServerId = _serverId,
                WebApplicationId = key.WebApplicationId,
                SiteCollectionId = key.SiteCollectionId,
                RequestType = key.RequestType,
                RequestCount = bucket.Count,
                Error4xxCount = bucket.Error4xx,
                Error5xxCount = bucket.Error5xx,
                Status503Count = bucket.Status503,
                BytesSent = bucket.BytesSent,
                UniqueUserCount = bucket.UniqueUsers.Count,
                AvgMs = p.AvgMs,
                P50Ms = p.P50Ms,
                P75Ms = p.P75Ms,
                P95Ms = p.P95Ms,
                P99Ms = p.P99Ms,
                MaxMs = p.MaxMs,
                Slow1sCount = bucket.Slow1s,
                Slow3sCount = bucket.Slow3s,
                Slow5sCount = bucket.Slow5s,
                StaticRequestCount = bucket.StaticCount,
                Auth401Count = bucket.Auth401,
                DynamicRequestCount = bucket.DynamicCount,
                FileSizeSmallCount = bucket.FileSizeSmall,
                FileSize1To10MbCount = bucket.FileSize1To10Mb,
                FileSize10To100MbCount = bucket.FileSize10To100Mb,
                FileSizeOver100MbCount = bucket.FileSizeOver100Mb,
                PercentileQuality = p.Quality
            });
            done.Add(key);
        }
        foreach (var k in done) _buckets.Remove(k);
        return result;
    }

    /// <summary>当前内存中未关闭窗口的桶数（用于监控 Agent 内存）。</summary>
    public int PendingBucketCount => _buckets.Count;

    /// <summary>
    /// 为一次“读取→上传/落盘→提交游标”事务创建深拷贝。
    /// 当上传和 spool 都失败时，采集器可恢复聚合状态，避免重读日志造成窗口重复累计。
    /// </summary>
    public IncrementalRequestAggregator Clone()
    {
        var clone = new IncrementalRequestAggregator(_serverId, _environmentId);
        foreach (var (key, bucket) in _buckets)
            clone._buckets[key] = bucket.Clone();
        return clone;
    }

    internal static DateTime FloorToBucket(DateTime t)
        => new(t.Ticks - t.Ticks % BucketTicks, t.Kind);

    private readonly record struct AggKey(
        DateTime BucketStart, long? WebApplicationId, long? SiteCollectionId, RequestType RequestType);

    private sealed class AggBucket
    {
        public long Count;
        public long Error4xx;
        public long Error5xx;
        public long Status503;
        public long BytesSent;
        public long Slow1s;
        public long Slow3s;
        public long Slow5s;
        public long StaticCount;
        public long Auth401;
        public long DynamicCount;
        public long FileSizeSmall;
        public long FileSize1To10Mb;
        public long FileSize10To100Mb;
        public long FileSizeOver100Mb;
        public readonly HashSet<string> UniqueUsers = new(StringComparer.Ordinal);
        public readonly List<int> LatenciesForPercentile = new();

        public void Add(IisLogRecord r, RequestClassification classification)
        {
            Count++;
            BytesSent += r.BytesSent;
            if (classification.Type == RequestType.Static) StaticCount++;
            if (r.StatusCode == 401) Auth401++;
            if (classification.IsCountableForPercentile) DynamicCount++;
            if (r.TimeTakenMs >= 1000) Slow1s++;
            if (r.TimeTakenMs >= 3000) Slow3s++;
            if (r.TimeTakenMs >= 5000) Slow5s++;
            if (r.BytesSent < 1_048_576) FileSizeSmall++;
            else if (r.BytesSent < 10_485_760) FileSize1To10Mb++;
            else if (r.BytesSent < 104_857_600) FileSize10To100Mb++;
            else FileSizeOver100Mb++;
            // 401 是集成认证握手噪声，不计入 4xx 错误（与 RequestAggregator 一致）
            if (r.StatusCode is >= 400 and < 500 and not 401) Error4xx++;
            if (r.StatusCode is >= 500 and < 600) Error5xx++;
            if (r.StatusCode == 503) Status503++;
            if (!string.IsNullOrEmpty(r.Username)) UniqueUsers.Add(r.Username!);
            if (classification.IsCountableForPercentile) LatenciesForPercentile.Add(r.TimeTakenMs);
        }

        public AggBucket Clone()
        {
            var clone = new AggBucket
            {
                Count = Count,
                Error4xx = Error4xx,
                Error5xx = Error5xx,
                Status503 = Status503,
                BytesSent = BytesSent,
                Slow1s = Slow1s,
                Slow3s = Slow3s,
                Slow5s = Slow5s,
                StaticCount = StaticCount,
                Auth401 = Auth401,
                DynamicCount = DynamicCount,
                FileSizeSmall = FileSizeSmall,
                FileSize1To10Mb = FileSize1To10Mb,
                FileSize10To100Mb = FileSize10To100Mb,
                FileSizeOver100Mb = FileSizeOver100Mb
            };
            clone.UniqueUsers.UnionWith(UniqueUsers);
            clone.LatenciesForPercentile.AddRange(LatenciesForPercentile);
            return clone;
        }
    }
}
