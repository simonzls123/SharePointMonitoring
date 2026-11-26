using Monitoring.Domain.Enums;
using Monitoring.Domain.Models;

namespace Monitoring.Domain.Aggregation;

/// <summary>
/// IIS 请求 5 分钟聚合。对应设计文档 10.1。
/// 按 server / web_application / site_collection / request_type / bucket_start 聚合，
/// 计算请求量、错误、字节、唯一用户与精确 P95/P99。
/// 分位仅纳入可计数请求（排除静态资源与大文件下载，见 7.1.4），count/错误/字节纳入全部。
/// </summary>
public sealed class RequestAggregator
{
    private static readonly long BucketTicks = TimeSpan.FromMinutes(5).Ticks;
    private readonly PercentileCalculator _percentile = new();

    public IReadOnlyList<RequestSummary> Aggregate(
        IEnumerable<IisLogRecord> records, long serverId, long? environmentId = null)
    {
        if (records is null) throw new ArgumentNullException(nameof(records));

        var groups = new Dictionary<AggKey, AggBucket>();

        foreach (var r in records)
        {
            var classification = r.Classification ?? default;
            var key = new AggKey(
                FloorToBucket(r.RequestTimeUtc),
                r.WebApplicationId,
                r.SiteCollectionId,
                classification.Type);

            if (!groups.TryGetValue(key, out var bucket))
            {
                bucket = new AggBucket();
                groups[key] = bucket;
            }

            bucket.Add(r, classification);
        }

        var result = new List<RequestSummary>(groups.Count);
        foreach (var (key, bucket) in groups)
        {
            var p = _percentile.Compute(bucket.LatenciesForPercentile);
            result.Add(new RequestSummary
            {
                BucketStart = key.BucketStart,
                EnvironmentId = environmentId,
                ServerId = serverId,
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
        }

        return result;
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

            // 401 在 SharePoint 集成/协商认证下是握手常态，不计入 4xx 错误率（与 RequestClassifier 一致）
            if (r.StatusCode is >= 400 and < 500 and not 401) Error4xx++;
            if (r.StatusCode is >= 500 and < 600) Error5xx++;
            if (r.StatusCode == 503) Status503++;

            if (!string.IsNullOrEmpty(r.Username)) UniqueUsers.Add(r.Username!);

            if (classification.IsCountableForPercentile)
                LatenciesForPercentile.Add(r.TimeTakenMs);
        }
    }
}
