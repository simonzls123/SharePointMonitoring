using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Monitoring.Agent.Config;
using Monitoring.Agent.Upload;
using Monitoring.Domain.Aggregation;
using Monitoring.Domain.Collection;
using Monitoring.Domain.Models;

namespace Monitoring.Agent.Collectors;

internal readonly record struct IisCollectionResult(
    int ItemCount,
    bool IsDurable,
    int LinesRead,
    int ParsedLines,
    long BytesConsumed,
    long FileLength,
    long NewPosition,
    DateTime? LastRecordUtc)
{
    public bool HasMore => NewPosition < FileLength;
}

/// <summary>
/// IIS 日志采集编排（设计文档 7.1）。
/// 流式增量读取 → W3C 解析 → Site 归属识别 → 请求分类 →（可选脱敏）→ 组装批次 → 上传。
/// 维护字段映射缓存；用户名/IP/查询串默认明文（内网定位用），MaskSensitiveData=true 时 hash 脱敏。
/// </summary>
public sealed class IisLogCollector
{
    private readonly IisLogReader _reader;
    private readonly IisLogParser _parser = new();
    private readonly SiteResolver _resolver;
    private readonly RequestClassifier _classifier = new();
    private readonly BatchUploader _uploader;
    private readonly AgentOptions _options;
    private IncrementalRequestAggregator? _aggregator;
    private IncrementalUserActivityAggregator _userActivityAggregator;
    private readonly Dictionary<string, IReadOnlyDictionary<string, int>> _fieldMaps =
        new(StringComparer.OrdinalIgnoreCase);

    public IisLogCollector(SiteResolver resolver, BatchUploader uploader, AgentOptions options, IisLogReader? reader = null)
    {
        _resolver = resolver;
        _uploader = uploader;
        _options = options;
        _reader = reader ?? new IisLogReader();
        _userActivityAggregator = new IncrementalUserActivityAggregator(_options.ServerId);
        if (_options.AgentSideAggregation)
            _aggregator = new IncrementalRequestAggregator(_options.ServerId);
    }

    private static readonly HashSet<string> AnomalyActions = new(StringComparer.OrdinalIgnoreCase)
    { "Download", "Upload", "Delete", "Lock", "MoveCopy", "CsomCall", "ProjectServerOp", "ApiWrite" };

    /// <summary>异常请求：慢/错(非401)/敏感动作。Agent 聚合模式下仅这些逐条上报明细。</summary>
    private static bool IsAnomaly(IisLogRecord r)
    {
        if (r.StatusCode >= 500) return true;
        if (r.StatusCode >= 400 && r.StatusCode != 401) return true;
        if (r.TimeTakenMs >= 2000) return true;
        return r.Action != null && AnomalyActions.Contains(r.Action);
    }

    /// <summary>兼容调用：采集一个日志文件的增量，返回本批生成的上传项数。</summary>
    public async Task<int> CollectOnceAsync(string filePath, IisLogCursor cursor, CancellationToken ct = default)
        => (await CollectOnceWithResultAsync(filePath, cursor, ct).ConfigureAwait(false)).ItemCount;

    /// <summary>
    /// 采集一个日志文件的增量。只有批次已送达、可靠进入 spool 或 quarantine 后才推进游标；
    /// 若本地落盘也失败，则恢复 Agent 侧聚合状态并保留旧游标。
    /// </summary>
    internal async Task<IisCollectionResult> CollectOnceWithResultAsync(
        string filePath, IisLogCursor cursor, CancellationToken ct = default)
    {
        if (!_fieldMaps.TryGetValue(filePath, out var fieldMap))
            fieldMap = PrimeFields(filePath);

        var batch = _reader.ReadBatch(filePath, cursor.Position, _options.BatchMaxLines);
        var items = new List<object>();
        var aggregatorSnapshot = _aggregator?.Clone();
        var userActivitySnapshot = _userActivityAggregator.Clone();
        DateTime? lastRecordUtc = null;
        // R3：文件身份 + generation（创建时间）+ 行字节偏移 + 原始行 hash 的稳定行键。
        var fileIdentity = GetFileIdentity(filePath);

        try
        {
            var consumedBytes = 0;
            var parsedLines = 0;
            foreach (var line in batch.Lines)
            {
                var lineOffset = cursor.Position + consumedBytes;
                consumedBytes += System.Text.Encoding.UTF8.GetByteCount(line);

                if (IisLogParser.IsFieldsHeader(line))
                {
                    fieldMap = _parser.ParseFieldsHeader(line);
                    _fieldMaps[filePath] = fieldMap;
                    continue;
                }
                if (IisLogParser.IsCommentLine(line)) continue;
                if (fieldMap == null) continue;

                var rec = _parser.TryParse(line, fieldMap);
                if (rec == null) continue;
                parsedLines++;
                if (!lastRecordUtc.HasValue || rec.RequestTimeUtc > lastRecordUtc.Value)
                    lastRecordUtc = rec.RequestTimeUtc;

                _resolver.ResolveInto(rec);
                rec.Classification = _classifier.Classify(rec);
                rec.Action = RequestClassifier.ResolveAction(rec);

                // 用户访问排行与工具行为必须覆盖全部 IIS 记录，包括 401/404/500 等失败请求。
                _userActivityAggregator.Add(rec);

                if (_aggregator != null)
                {
                    // 边采边聚：全部喂聚合；仅异常逐条上报明细
                    _aggregator.Add(rec);
                    if (IsAnomaly(rec)) items.Add(WrapItem("iis_request", ToPayload(rec, fileIdentity, lineOffset, line)));
                }
                else
                {
                    items.Add(WrapItem("iis_request", ToPayload(rec, fileIdentity, lineOffset, line)));
                }
            }

            // 聚合模式：每个字节批次都输出幂等 summary 分片；中心按窗口累加。
            // 不把当前窗口留在内存，避免游标已推进但 Agent 在窗口关闭前退出而漏统计。
            if (_aggregator != null)
            {
                foreach (var s in _aggregator.FlushAll())
                {
                    items.Add(WrapItem("request_5min", ToSummaryPayload(s)));
                    items.Add(WrapItem("request_quality", ToQualityPayload(s)));
                }
            }

            // 每次读批次都生成可累加的 5 分钟用户活动分片，避免 Agent 重启丢失当前窗口。
            foreach (var activity in _userActivityAggregator.FlushAll())
                items.Add(WrapItem("iis_user_5min", ToUserActivityPayload(activity)));

            var durable = true;
            if (items.Count > 0)
            {
                // 文件字节区间生成稳定 batchId：若上传成功后、游标 checkpoint 前进程退出，
                // 重启重读同一区间仍命中中心 batchId 幂等，不会把聚合分片重复累加。
                // AC-11：检测到文件清空重建/轮转（Position 越过文件末尾）时推进代次，
                // 使新代次批次携带不同的幂等键。
                if (batch.RotationDetected) cursor.Generation++;
                var json = BuildBatchJson(items, filePath, cursor.Generation, cursor.Position, batch.NewPosition);
                var upload = await _uploader.UploadAsync(json, ct).ConfigureAwait(false);
                durable = upload.IsDurable;
            }

            if (!durable)
            {
                if (aggregatorSnapshot != null) _aggregator = aggregatorSnapshot;
                _userActivityAggregator = userActivitySnapshot;
                return new IisCollectionResult(
                    items.Count, false, batch.Lines.Count, parsedLines, batch.BytesConsumed,
                    batch.FileLength, cursor.Position, cursor.LastRecordUtc);
            }

            cursor.Position = batch.NewPosition;
            cursor.LastReadUtc = DateTime.UtcNow;
            cursor.LogFile = filePath;
            if (lastRecordUtc.HasValue) cursor.LastRecordUtc = lastRecordUtc;
            return new IisCollectionResult(
                items.Count, true, batch.Lines.Count, parsedLines, batch.BytesConsumed,
                batch.FileLength, batch.NewPosition, cursor.LastRecordUtc);
        }
        catch
        {
            if (aggregatorSnapshot != null) _aggregator = aggregatorSnapshot;
            _userActivityAggregator = userActivitySnapshot;
            throw;
        }
    }

    private static object WrapItem(string type, object payload) => new { type, payload };

    private static object ToSummaryPayload(Monitoring.Domain.Models.RequestSummary s) => new
    {
        bucketStart = s.BucketStart,
        environmentId = s.EnvironmentId,
        serverId = s.ServerId,
        webApplicationId = s.WebApplicationId,
        siteCollectionId = s.SiteCollectionId,
        requestType = s.RequestType.ToString(),
        requestCount = s.RequestCount,
        error4xxCount = s.Error4xxCount,
        error5xxCount = s.Error5xxCount,
        status503Count = s.Status503Count,
        avgMs = s.AvgMs,
        p95Ms = s.P95Ms,
        p99Ms = s.P99Ms,
        maxMs = s.MaxMs,
        bytesSent = s.BytesSent,
        uniqueUserCount = s.UniqueUserCount,
        percentileQuality = s.PercentileQuality.ToString()
    };

    private object ToUserActivityPayload(IisUserActivitySummary s) => new
    {
        bucketStart = s.BucketStart,
        environmentId = s.EnvironmentId,
        serverId = s.ServerId,
        webApplicationId = s.WebApplicationId,
        siteCollectionId = s.SiteCollectionId,
        username = s.Username == "(anonymous)" ? s.Username : Mask(s.Username, 256),
        clientIp = s.ClientIp == "(unknown)" ? s.ClientIp : Mask(s.ClientIp, 100),
        clientFamily = s.ClientFamily,
        clientConfidence = s.ClientConfidence,
        actionGroup = s.ActionGroup,
        isWebDav = s.IsWebDav,
        isAutomation = s.IsAutomation,
        requestCount = s.RequestCount,
        successCount = s.SuccessCount,
        failureCount = s.FailureCount,
        error4xxCount = s.Error4xxCount,
        error5xxCount = s.Error5xxCount,
        webDavOperationCount = s.WebDavOperationCount,
        writeOperationCount = s.WriteOperationCount,
        distinctUriCount = s.DistinctUriCount,
        bytesSent = s.BytesSent,
        bytesReceived = s.BytesReceived,
        firstSeenUtc = s.FirstSeenUtc,
        lastSeenUtc = s.LastSeenUtc,
        sampleUri = Truncate(s.SampleUri, 2000),
        sampleUserAgent = Truncate(s.SampleUserAgent, 1000)
    };

    private static object ToQualityPayload(Monitoring.Domain.Models.RequestSummary s) => new
    {
        bucketStart = s.BucketStart,
        serverId = s.ServerId,
        webApplicationId = s.WebApplicationId,
        siteCollectionId = s.SiteCollectionId,
        requestType = s.RequestType.ToString(),
        requestCount = s.RequestCount,
        dynamicRequestCount = s.DynamicRequestCount,
        staticRequestCount = s.StaticRequestCount,
        auth401Count = s.Auth401Count,
        avgMs = s.AvgMs,
        p50Ms = s.P50Ms,
        p75Ms = s.P75Ms,
        p95Ms = s.P95Ms,
        p99Ms = s.P99Ms,
        maxMs = s.MaxMs,
        slow1sCount = s.Slow1sCount,
        slow3sCount = s.Slow3sCount,
        slow5sCount = s.Slow5sCount,
        fileSizeSmallCount = s.FileSizeSmallCount,
        fileSize1To10MbCount = s.FileSize1To10MbCount,
        fileSize10To100MbCount = s.FileSize10To100MbCount,
        fileSizeOver100MbCount = s.FileSizeOver100MbCount,
        percentileQuality = s.PercentileQuality.ToString()
    };

    /// <summary>从文件头扫描 #Fields，建立字段映射（不消费数据游标）。</summary>
    internal IReadOnlyDictionary<string, int>? PrimeFields(string filePath)
    {
        var head = _reader.ReadBatch(filePath, 0, 50);
        foreach (var line in head.Lines)
        {
            if (IisLogParser.IsFieldsHeader(line))
            {
                var map = _parser.ParseFieldsHeader(line);
                _fieldMaps[filePath] = map;
                return map;
            }
        }
        return null;
    }

    private object ToPayload(IisLogRecord r, string fileIdentity, long lineOffset, string rawLine)
    {
        var classification = r.Classification ?? default;
        return new
        {
            serverId = _options.ServerId,
            requestTime = r.RequestTimeUtc,
            csHost = r.Host,
            csMethod = r.Method,
            uriStem = r.UriStem,
            // 用户名/IP/查询串：默认明文（内网定位用），MaskSensitiveData=true 时 SHA256 脱敏
            uriQuery = Mask(r.UriQuery, 2000),
            username = Mask(r.Username, 256),
            clientIp = Mask(r.ClientIp, 100),
            userAgent = r.UserAgent,
            referer = Truncate(r.Referer, 2000),
            action = r.Action,
            statusCode = r.StatusCode,
            subStatus = r.SubStatus,
            win32Status = r.Win32Status,
            bytesSent = r.BytesSent,
            bytesReceived = r.BytesReceived,
            timeTakenMs = r.TimeTakenMs,
            requestType = classification.Type.ToString(),
            siteCollectionId = r.SiteCollectionId,
            lineKey = BuildLineKey(r, fileIdentity, lineOffset, rawLine)
        };
    }

    /// <summary>R3：文件身份 = 规范化路径 + 创建时间（generation）。轮转/重建后创建时间变化，行键随之变化。</summary>
    private static string GetFileIdentity(string filePath)
    {
        try
        {
            var full = Path.GetFullPath(filePath);
            return $"{full}|{File.GetCreationTimeUtc(full).Ticks}";
        }
        catch { return Path.GetFullPath(filePath); }
    }

    /// <summary>按开关脱敏：脱敏时返回 SHA256 截断 hash，否则返回明文（按列宽截断）。</summary>
    private string? Mask(string? input, int maxLen)
    {
        if (string.IsNullOrEmpty(input)) return null;
        if (_options.MaskSensitiveData) return Hash(input);
        return input!.Length > maxLen ? input.Substring(0, maxLen) : input;
    }

    private static string? Truncate(string? s, int maxLen)
        => string.IsNullOrEmpty(s) ? null : (s!.Length > maxLen ? s.Substring(0, maxLen) : s);

    private string BuildBatchJson(List<object> items, string filePath, long generation, long startPosition, long endPosition)
    {
        // items 已是 { type, payload } 形态（WrapItem），直接序列化；generation 参与幂等键（AC-11）。
        var batch = new
        {
            batchId = "iis-" + Hash($"{_options.AgentId}|{Path.GetFullPath(filePath)}|{generation}|{startPosition}|{endPosition}"),
            agentId = _options.AgentId,
            items
        };
        return JsonSerializer.Serialize(batch);
    }

    /// <summary>
    /// R3 稳定行键：ServerId | 文件身份(路径+创建时间=generation) | 行字节偏移 | 原始行内容 hash。
    /// 业务字段不再参与：同毫秒同 URI 不同 client_ip 的真实请求（高频 404/批量脚本）不再碰撞；
    /// 文件截断重写后同偏移不同内容 → rawLineHash 不同 → 不误判重复。
    /// </summary>
    private string BuildLineKey(IisLogRecord r, string fileIdentity, long lineOffset, string rawLine)
        => Hash($"{_options.ServerId}|{fileIdentity}|{lineOffset}|{Hash(rawLine)}")!;

    /// <summary>SHA256 截断 hash，用于脱敏与幂等键。</summary>
    private static string? Hash(string? input)
    {
        if (string.IsNullOrEmpty(input)) return null;
        using var sha = SHA256.Create();
        var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(bytes).Substring(0, 32).ToLowerInvariant();
    }
}
