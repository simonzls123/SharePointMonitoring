using Monitoring.Domain.Collection;
using Monitoring.Domain.Models;

namespace Monitoring.Domain.Aggregation;

/// <summary>
/// 将所有 IIS 请求按 5 分钟、用户、来源 IP、客户端和动作聚合。支持分批 flush，中心端按键累加。
/// </summary>
public sealed class IncrementalUserActivityAggregator
{
    private static readonly long BucketTicks = TimeSpan.FromMinutes(5).Ticks;
    private readonly long _serverId;
    private readonly long? _environmentId;
    private readonly Dictionary<ActivityKey, ActivityBucket> _buckets = new();

    public IncrementalUserActivityAggregator(long serverId, long? environmentId = null)
    {
        _serverId = serverId;
        _environmentId = environmentId;
    }

    public void Add(IisLogRecord record)
    {
        var client = ClientActivityClassifier.Classify(record);
        var actionGroup = ClientActivityClassifier.ResolveActionGroup(record, client);
        var key = new ActivityKey(
            FloorToBucket(record.RequestTimeUtc),
            record.WebApplicationId,
            record.SiteCollectionId,
            Normalize(record.Username, "(anonymous)"),
            Normalize(record.ClientIp, "(unknown)"),
            client.Family,
            client.Confidence,
            actionGroup,
            client.IsWebDav,
            client.IsAutomation);

        if (!_buckets.TryGetValue(key, out var bucket))
        {
            bucket = new ActivityBucket();
            _buckets[key] = bucket;
        }
        bucket.Add(record, client, actionGroup);
    }

    /// <summary>输出当前批次累计的全部窗口并清空；中心端会把同一 5 分钟键的多个分片累加。</summary>
    public IReadOnlyList<IisUserActivitySummary> FlushAll()
    {
        var result = _buckets.Select(pair => ToSummary(pair.Key, pair.Value)).ToList();
        _buckets.Clear();
        return result;
    }

    public int PendingBucketCount => _buckets.Count;

    public IncrementalUserActivityAggregator Clone()
    {
        var clone = new IncrementalUserActivityAggregator(_serverId, _environmentId);
        foreach (var (key, bucket) in _buckets)
            clone._buckets[key] = bucket.Clone();
        return clone;
    }

    private IisUserActivitySummary ToSummary(ActivityKey key, ActivityBucket bucket) => new()
    {
        BucketStart = key.BucketStart,
        EnvironmentId = _environmentId,
        ServerId = _serverId,
        WebApplicationId = key.WebApplicationId,
        SiteCollectionId = key.SiteCollectionId,
        Username = key.Username,
        ClientIp = key.ClientIp,
        ClientFamily = key.ClientFamily,
        ClientConfidence = key.ClientConfidence,
        ActionGroup = key.ActionGroup,
        IsWebDav = key.IsWebDav,
        IsAutomation = key.IsAutomation,
        RequestCount = bucket.RequestCount,
        SuccessCount = bucket.SuccessCount,
        FailureCount = bucket.FailureCount,
        Error4xxCount = bucket.Error4xxCount,
        Error5xxCount = bucket.Error5xxCount,
        WebDavOperationCount = bucket.WebDavOperationCount,
        WriteOperationCount = bucket.WriteOperationCount,
        DistinctUriCount = bucket.Uris.Count,
        BytesSent = bucket.BytesSent,
        BytesReceived = bucket.BytesReceived,
        FirstSeenUtc = bucket.FirstSeenUtc,
        LastSeenUtc = bucket.LastSeenUtc,
        SampleUri = bucket.SampleUri,
        SampleUserAgent = bucket.SampleUserAgent
    };

    private static DateTime FloorToBucket(DateTime value)
        => new(value.Ticks - value.Ticks % BucketTicks, value.Kind);

    private static string Normalize(string? value, string fallback)
        => string.IsNullOrWhiteSpace(value) || value == "-" ? fallback : value.Trim();

    private readonly record struct ActivityKey(
        DateTime BucketStart,
        long? WebApplicationId,
        long? SiteCollectionId,
        string Username,
        string ClientIp,
        string ClientFamily,
        string ClientConfidence,
        string ActionGroup,
        bool IsWebDav,
        bool IsAutomation);

    private sealed class ActivityBucket
    {
        public long RequestCount;
        public long SuccessCount;
        public long FailureCount;
        public long Error4xxCount;
        public long Error5xxCount;
        public long WebDavOperationCount;
        public long WriteOperationCount;
        public long BytesSent;
        public long BytesReceived;
        public DateTime FirstSeenUtc = DateTime.MaxValue;
        public DateTime LastSeenUtc = DateTime.MinValue;
        public string? SampleUri;
        public string? SampleUserAgent;
        public readonly HashSet<string> Uris = new(StringComparer.OrdinalIgnoreCase);

        public void Add(IisLogRecord record, ClientActivityClassification client, string actionGroup)
        {
            RequestCount++;
            if (record.StatusCode is >= 200 and < 400) SuccessCount++;
            if (record.StatusCode >= 400) FailureCount++;
            if (record.StatusCode is >= 400 and < 500) Error4xxCount++;
            if (record.StatusCode is >= 500 and < 600) Error5xxCount++;
            if (client.IsWebDav) WebDavOperationCount++;
            if (actionGroup is "WebDavWrite" or "ApiWrite" or "ContentWrite") WriteOperationCount++;
            BytesSent += Math.Max(0, record.BytesSent);
            BytesReceived += Math.Max(0, record.BytesReceived);
            if (!string.IsNullOrWhiteSpace(record.UriStem)) Uris.Add(record.UriStem);
            if (record.RequestTimeUtc < FirstSeenUtc) FirstSeenUtc = record.RequestTimeUtc;
            if (record.RequestTimeUtc > LastSeenUtc) LastSeenUtc = record.RequestTimeUtc;
            SampleUri ??= Truncate(record.UriStem, 2000);
            SampleUserAgent ??= Truncate(record.UserAgent, 1000);
        }

        public ActivityBucket Clone()
        {
            var clone = new ActivityBucket
            {
                RequestCount = RequestCount,
                SuccessCount = SuccessCount,
                FailureCount = FailureCount,
                Error4xxCount = Error4xxCount,
                Error5xxCount = Error5xxCount,
                WebDavOperationCount = WebDavOperationCount,
                WriteOperationCount = WriteOperationCount,
                BytesSent = BytesSent,
                BytesReceived = BytesReceived,
                FirstSeenUtc = FirstSeenUtc,
                LastSeenUtc = LastSeenUtc,
                SampleUri = SampleUri,
                SampleUserAgent = SampleUserAgent
            };
            foreach (var uri in Uris) clone.Uris.Add(uri);
            return clone;
        }

        private static string? Truncate(string? value, int length)
            => string.IsNullOrEmpty(value) ? null : value.Length <= length ? value : value[..length];
    }
}
