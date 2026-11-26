using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Monitoring.Api.Contracts;
using Monitoring.Infrastructure;
using Monitoring.Infrastructure.Entities;

namespace Monitoring.Api.Services;

public readonly record struct AuthenticatedServerIdentity(long ServerId, long EnvironmentId);

/// <summary>
/// 采集接收服务（设计文档 8.1 / 8.3 / 13.1）。
/// 通过 batch_id 实现幂等，按 type 将记录路由到对应指标表。
/// </summary>
public sealed class IngestService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };
    private static readonly HashSet<string> ServerScopedTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "iis_request", "request_5min", "iis_user_5min", "server_perf", "event_log", "uls_log", "app_pool", "service_status"
    };
    private readonly MonitoringDbContext _db;
    private readonly ILogger<IngestService>? _logger;

    public IngestService(MonitoringDbContext db, ILogger<IngestService>? logger = null)
    {
        _db = db;
        _logger = logger;
    }

    public static bool RequiresServerBinding(IngestBatchRequest req)
        => req.Items?.Any(item => ServerScopedTypes.Contains(item.Type ?? string.Empty)) == true;

    public async Task<IngestResult> IngestAsync(
        IngestBatchRequest req, AuthenticatedServerIdentity? authenticatedServer = null)
    {
        if (string.IsNullOrWhiteSpace(req.BatchId))
            return new IngestResult(0, 0, false);

        // 幂等：同 batchId 不重复入库
        if (await _db.IngestBatches.AnyAsync(b => b.BatchId == req.BatchId))
            return new IngestResult(0, 0, true);

        int accepted = 0, rejected = 0;
        var dirtyBuckets = new HashSet<DateTime>();
        var auditEvents = new List<SpAuditEvent>();
        var viewRows = new List<SpViewAccess>();
        var summaryRows = new List<Request5minSummary>();
        var userActivityRows = new List<IisUserActivity5min>();
        var rawRows = new List<IisRequestRaw>();
        var ulsRows = new List<UlsLogRaw>();
        var eventRows = new List<EventLogRaw>();
        foreach (var item in req.Items ?? new List<IngestItem>())
        {
            try
            {
                if (Route(item, dirtyBuckets, auditEvents, viewRows, summaryRows, userActivityRows, rawRows, ulsRows, eventRows,
                        authenticatedServer)) accepted++;
                else
                {
                    rejected++;
                    _logger?.LogWarning("采集批次 {BatchId} 含未知类型 {Type}，已拒绝", req.BatchId, item.Type);
                }
            }
            catch (Exception ex)
            {
                rejected++;
                _logger?.LogWarning(ex, "采集批次 {BatchId} 的 {Type} 记录入库失败，已拒绝", req.BatchId, item.Type);
            }
        }

        // IIS 明细按 line_key 去重后插入：重发/spool 补传幂等，避免唯一索引 ix_iis_request_raw_line_key 冲突导致整批 500
        accepted -= await DedupIisAsync(rawRows);
        // ULS / 事件日志同理按 line_key 去重（重发/spool 补传幂等；line_key 索引已降为普通索引，去重在此保证不插重复）
        accepted -= await DedupUlsAsync(ulsRows);
        accepted -= await DedupEventLogAsync(eventRows);
        // 标记受本批 IIS 明细影响的 5 分钟窗口为脏，供回补任务重算（晚到/乱序数据不丢）
        await MarkDirtyWindowsAsync(dirtyBuckets);
        // SharePoint 审计事件按 DedupKey 去重插入（时间窗重叠/重试不产生重复）
        accepted -= await DedupAuditAsync(auditEvents);
        // View 访问聚合：按 (用户,文档,天) upsert 累加计数
        await UpsertViewAccessAsync(viewRows);
        // Agent 侧预聚合的 5 分钟 summary：同一窗口可能跨文件/5000行字节批次，按窗口键累加分片；
        // batch_id 保证崩溃重读、网络重传不重复累加。
        await UpsertSummariesAsync(summaryRows);
        // 用户活动是 Agent 按读取批次切出的分片，同一 5 分钟键需要累加；batch_id 保证重传不重复累加。
        await UpsertUserActivitiesAsync(userActivityRows);

        _db.IngestBatches.Add(new IngestBatch
        {
            BatchId = req.BatchId,
            AgentId = req.AgentId,
            ReceivedAt = DateTime.UtcNow,
            RecordCount = accepted
        });

        await _db.SaveChangesAsync();
        return new IngestResult(accepted, rejected, false);
    }

    private static readonly TimeSpan FiveMin = TimeSpan.FromMinutes(5);

    /// <summary>把脏窗口写入 dirty_aggregation_window（按桶去重，已存在未处理则跳过）。</summary>
    private async Task MarkDirtyWindowsAsync(HashSet<DateTime> buckets)
    {
        if (buckets.Count == 0) return;
        var existing = (await _db.DirtyAggregationWindows
            .Where(d => !d.Processed && buckets.Contains(d.BucketStart))
            .Select(d => d.BucketStart).ToListAsync()).ToHashSet();
        foreach (var b in buckets)
        {
            if (existing.Contains(b)) continue;
            _db.DirtyAggregationWindows.Add(new DirtyAggregationWindow { BucketStart = b, MarkedAt = DateTime.UtcNow, Processed = false });
        }
    }

    private static DateTime FloorTo5Min(DateTime t)
        => new(t.Ticks - t.Ticks % FiveMin.Ticks, DateTimeKind.Utc);

    private static readonly HashSet<string> AnomalyActions = new(StringComparer.OrdinalIgnoreCase)
    { "Download", "Upload", "Delete", "Lock", "MoveCopy", "CsomCall", "ProjectServerOp", "ApiWrite" };

    /// <summary>异常请求判定：慢(≥2000ms) / 错误(5xx 或 4xx 非 401) / 敏感动作。异常行长保留可追溯，正常行短保留。</summary>
    private static bool IsAnomalous(IisRequestRaw r)
    {
        if (r.StatusCode >= 500) return true;
        if (r.StatusCode >= 400 && r.StatusCode != 401) return true; // 401 是握手噪声，不算异常
        if (r.TimeTakenMs >= 2000) return true;
        return r.Action != null && AnomalyActions.Contains(r.Action);
    }

    /// <summary>按 DedupKey 过滤已存在的审计事件后批量插入，返回被去重跳过的条数。</summary>
    private async Task<int> DedupAuditAsync(List<SpAuditEvent> events)
    {
        if (events.Count == 0) return 0;
        var keys = events.Select(e => e.DedupKey).Where(k => !string.IsNullOrEmpty(k)).Distinct().ToList();
        var existing = (await _db.SpAuditEvents.Where(e => keys.Contains(e.DedupKey))
            .Select(e => e.DedupKey).ToListAsync()).ToHashSet();
        var seen = new HashSet<string>(existing);
        var skipped = 0;
        foreach (var e in events)
        {
            if (string.IsNullOrEmpty(e.DedupKey) || !seen.Add(e.DedupKey)) { skipped++; continue; }
            e.IngestedAt = DateTime.UtcNow;
            _db.SpAuditEvents.Add(e);
        }
        return skipped;
    }

    /// <summary>View 访问聚合 upsert：按 GroupKey 累加 AccessCount，合并 First/Last 时间。</summary>
    private async Task UpsertViewAccessAsync(List<SpViewAccess> rows)
    {
        if (rows.Count == 0) return;
        // 现场修正（2026-09-22）：
        // 1) 审计侧 DocLocation 原来是 `sites/ArchTest01/...`（无前导斜杠、大小写原样），
        //    IIS 侧是 `/sites/archtest01/...`（归一化）→ 同一文档会写成两行、页面出现重复项。
        //    这里统一走 AccessUrlNormalizer，和 IIS 口径对齐（组键也随之对齐）。
        // 2) 系统/服务账号（SHAREPOINT\system、机器账号$、应用池）不是"人在看文档"，
        //    计入会让"活跃用户"榜被系统账号占满。
        foreach (var r in rows)
        {
            var norm = Archive.Core.Access.AccessUrlNormalizer.Normalize(r.DocLocation);
            r.DocLocation = norm.Length == 0 ? r.DocLocation : norm;
        }
        rows.RemoveAll(r => string.IsNullOrWhiteSpace(r.UserLogin) || ArchiveService.IsSystemUser(r.UserLogin));
        if (rows.Count == 0) return;

        // 先合并本批同 GroupKey
        foreach (var r in rows) r.GroupKey = ViewGroupKey(r.SiteId, r.UserLogin, r.DocLocation, r.AccessDate);
        var merged = rows.GroupBy(r => r.GroupKey).Select(g =>
        {
            var first = g.First();
            first.AccessCount = g.Sum(x => x.AccessCount);
            first.FirstAtUtc = g.Min(x => x.FirstAtUtc);
            first.LastAtUtc = g.Max(x => x.LastAtUtc);
            return first;
        }).ToList();

        var keys = merged.Select(m => m.GroupKey).ToList();
        var existing = await _db.SpViewAccesses.Where(v => keys.Contains(v.GroupKey)).ToListAsync();
        var byKey = existing.ToDictionary(v => v.GroupKey);
        foreach (var m in merged)
        {
            if (byKey.TryGetValue(m.GroupKey, out var e))
            {
                e.AccessCount += m.AccessCount;
                if (m.FirstAtUtc < e.FirstAtUtc) e.FirstAtUtc = m.FirstAtUtc;
                if (m.LastAtUtc > e.LastAtUtc) e.LastAtUtc = m.LastAtUtc;
            }
            else
            {
                _db.SpViewAccesses.Add(m);
                byKey[m.GroupKey] = m; // 防本批内重复键二次插入
            }
        }
    }

    private static string ViewGroupKey(Guid siteId, string? user, string? doc, DateTime date)
        => ViewAccessKeys.GroupKey(siteId, user, doc, date);

    /// <summary>
    /// Agent 侧聚合的 5 分钟 summary 分片累加（按 server+bucket+site+type+webapp）。
    /// 总数/错误/字节精确相加；平均值按请求数加权；跨分片无法重建完整分位样本，
    /// p95/p99 取保守最大值并标记 Approximate。batchId 在进入本方法前已保证幂等。
    /// </summary>
    private async Task UpsertSummariesAsync(List<Request5minSummary> rows)
    {
        if (rows.Count == 0) return;

        // 先在请求内合并，再一次查询覆盖时间段，避免每个 summary 一次 SELECT 的 N+1 瓶颈。
        var incoming = new Dictionary<SummaryKey, Request5minSummary>();
        foreach (var row in rows)
        {
            var key = ToSummaryKey(row);
            if (incoming.TryGetValue(key, out var target)) MergeSummaryFragment(target, row);
            else incoming[key] = row;
        }

        var serverIds = incoming.Keys.Select(x => x.ServerId).Distinct().ToList();
        var minBucket = incoming.Keys.Min(x => x.BucketStart);
        var maxBucket = incoming.Keys.Max(x => x.BucketStart);
        var existingRows = await _db.Request5minSummaries
            .Where(x => serverIds.Contains(x.ServerId)
                        && x.BucketStart >= minBucket && x.BucketStart <= maxBucket)
            .ToListAsync();
        var existingByKey = new Dictionary<SummaryKey, Request5minSummary>();
        foreach (var row in existingRows)
        {
            var key = ToSummaryKey(row);
            if (!existingByKey.TryGetValue(key, out var target))
            {
                existingByKey[key] = row;
                continue;
            }

            // 兼容历史并发可能留下的重复窗口：合并到第一行并删除多余行。
            MergeSummaryFragment(target, row);
            _db.Request5minSummaries.Remove(row);
        }

        foreach (var (key, fragment) in incoming)
        {
            if (!existingByKey.TryGetValue(key, out var existing))
            {
                _db.Request5minSummaries.Add(fragment);
                existingByKey[key] = fragment;
                continue;
            }
            MergeSummaryFragment(existing, fragment);
        }
    }

    private static void MergeSummaryFragment(Request5minSummary existing, Request5minSummary fragment)
    {
        var previousCount = Math.Max(0, existing.RequestCount);
        var fragmentCount = Math.Max(0, fragment.RequestCount);
        var combinedCount = SaturatingAdd(previousCount, fragmentCount);
        if (combinedCount > 0)
        {
            existing.AvgMs = decimal.Round(
                (existing.AvgMs * previousCount + fragment.AvgMs * fragmentCount) / combinedCount,
                2,
                MidpointRounding.AwayFromZero);
        }
        existing.RequestCount = combinedCount;
        existing.Error4xxCount = SaturatingAdd(existing.Error4xxCount, fragment.Error4xxCount);
        existing.Error5xxCount = SaturatingAdd(existing.Error5xxCount, fragment.Error5xxCount);
        existing.Status503Count = SaturatingAdd(existing.Status503Count, fragment.Status503Count);
        existing.P95Ms = Math.Max(existing.P95Ms, fragment.P95Ms);
        existing.P99Ms = Math.Max(existing.P99Ms, fragment.P99Ms);
        existing.MaxMs = Math.Max(existing.MaxMs, fragment.MaxMs);
        existing.BytesSent = SaturatingAdd(existing.BytesSent, fragment.BytesSent);
        existing.UniqueUserCount = SaturatingAdd(existing.UniqueUserCount, fragment.UniqueUserCount);
        existing.PercentileQuality = previousCount > 0 && fragmentCount > 0
            ? "Approximate"
            : fragment.PercentileQuality;
        existing.EnvironmentId ??= fragment.EnvironmentId;
    }

    private static SummaryKey ToSummaryKey(Request5minSummary row)
        => new(row.ServerId, row.BucketStart, row.WebApplicationId, row.SiteCollectionId, row.RequestType);

    private readonly record struct SummaryKey(
        long ServerId,
        DateTime BucketStart,
        long? WebApplicationId,
        long? SiteCollectionId,
        string RequestType);

    private static long SaturatingAdd(long left, long right)
    {
        if (right > 0 && left > long.MaxValue - right) return long.MaxValue;
        if (right < 0 && left < long.MinValue - right) return long.MinValue;
        return left + right;
    }

    private static int SaturatingAdd(int left, int right)
    {
        if (right > 0 && left > int.MaxValue - right) return int.MaxValue;
        if (right < 0 && left < int.MinValue - right) return int.MinValue;
        return left + right;
    }

    private async Task UpsertUserActivitiesAsync(List<IisUserActivity5min> rows)
    {
        if (rows.Count == 0) return;

        foreach (var row in rows)
        {
            row.Username = Normalize(row.Username, "(anonymous)", 256);
            row.ClientIp = Normalize(row.ClientIp, "(unknown)", 100);
            row.ClientFamily = Normalize(row.ClientFamily, "Unknown", 50);
            row.ClientConfidence = Normalize(row.ClientConfidence, "Low", 20);
            row.ActionGroup = Normalize(row.ActionGroup, "Other", 50);
            row.GroupKey = UserActivityGroupKey(row);
        }

        var merged = rows.GroupBy(x => x.GroupKey, StringComparer.Ordinal).Select(group =>
        {
            var first = group.First();
            first.RequestCount = group.Sum(x => x.RequestCount);
            first.SuccessCount = group.Sum(x => x.SuccessCount);
            first.FailureCount = group.Sum(x => x.FailureCount);
            first.Error4xxCount = group.Sum(x => x.Error4xxCount);
            first.Error5xxCount = group.Sum(x => x.Error5xxCount);
            first.WebDavOperationCount = group.Sum(x => x.WebDavOperationCount);
            first.WriteOperationCount = group.Sum(x => x.WriteOperationCount);
            first.DistinctUriCount = group.Sum(x => x.DistinctUriCount);
            first.BytesSent = group.Sum(x => x.BytesSent);
            first.BytesReceived = group.Sum(x => x.BytesReceived);
            first.FirstSeenUtc = group.Min(x => x.FirstSeenUtc);
            first.LastSeenUtc = group.Max(x => x.LastSeenUtc);
            first.SampleUri ??= group.Select(x => x.SampleUri).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x));
            first.SampleUserAgent ??= group.Select(x => x.SampleUserAgent).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x));
            return first;
        }).ToList();

        foreach (var chunk in merged.Chunk(500))
        {
            var keys = chunk.Select(x => x.GroupKey).ToList();
            var existing = await _db.IisUserActivities.Where(x => keys.Contains(x.GroupKey)).ToListAsync();
            var byKey = existing.ToDictionary(x => x.GroupKey, StringComparer.Ordinal);
            foreach (var row in chunk)
            {
                if (!byKey.TryGetValue(row.GroupKey, out var target))
                {
                    _db.IisUserActivities.Add(row);
                    byKey[row.GroupKey] = row;
                    continue;
                }

                target.RequestCount += row.RequestCount;
                target.SuccessCount += row.SuccessCount;
                target.FailureCount += row.FailureCount;
                target.Error4xxCount += row.Error4xxCount;
                target.Error5xxCount += row.Error5xxCount;
                target.WebDavOperationCount += row.WebDavOperationCount;
                target.WriteOperationCount += row.WriteOperationCount;
                target.DistinctUriCount += row.DistinctUriCount;
                target.BytesSent += row.BytesSent;
                target.BytesReceived += row.BytesReceived;
                if (row.FirstSeenUtc < target.FirstSeenUtc) target.FirstSeenUtc = row.FirstSeenUtc;
                if (row.LastSeenUtc > target.LastSeenUtc) target.LastSeenUtc = row.LastSeenUtc;
                target.SampleUri ??= row.SampleUri;
                target.SampleUserAgent ??= row.SampleUserAgent;
            }
        }
    }

    private static string UserActivityGroupKey(IisUserActivity5min row)
    {
        var raw = string.Join("|", row.ServerId, row.BucketStart.ToUniversalTime().Ticks,
            row.WebApplicationId, row.SiteCollectionId, row.Username, row.ClientIp,
            row.ClientFamily, row.ClientConfidence, row.ActionGroup, row.IsWebDav, row.IsAutomation);
        using var sha = System.Security.Cryptography.SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(raw))).ToLowerInvariant();
    }

    private static string Normalize(string? value, string fallback, int maxLength)
    {
        var result = string.IsNullOrWhiteSpace(value) || value == "-" ? fallback : value.Trim();
        return result.Length <= maxLength ? result : result[..maxLength];
    }

    /// <summary>IIS 明细按 line_key 去重插入：批内去重 + 跳过库中已存在 line_key（agent 重发/spool 补传幂等，避免唯一索引冲突使整批 500）。返回跳过的重复数。</summary>
    private async Task<int> DedupIisAsync(List<IisRequestRaw> rows)
    {
        if (rows.Count == 0) return 0;
        var byKey = new Dictionary<string, IisRequestRaw>(StringComparer.Ordinal);
        var noKey = new List<IisRequestRaw>();
        foreach (var r in rows)
        {
            if (string.IsNullOrEmpty(r.LineKey)) { noKey.Add(r); continue; }
            if (!byKey.ContainsKey(r.LineKey)) byKey[r.LineKey] = r; // 批内重复保留首条
        }
        int skipped = rows.Count - byKey.Count - noKey.Count;
        var existing = new HashSet<string>(StringComparer.Ordinal);
        foreach (var chunk in byKey.Keys.Chunk(1000)) // 分块查询，避免 IN 参数超 2100 限制
        {
            // 现场缺陷（2026-09-23）：`Chunk()` 返回的是 **数组**，数组的 Contains 在 .NET 10 上会被
            // 解析成 MemoryExtensions.Contains(ReadOnlySpan<T>,T)，EF 参数提取阶段直接抛
            //   TypeLoadException: GenericArguments[1], 'System.ReadOnlySpan`1[System.String]' …
            // ⇒ 只要批里带 iis_request 明细，整个采集批次就 500（集成测试 ApiIntegrationTests 就是这么红的）。
            // 必须先 materialize 成 List 再进 EF 查询。
            var chunkKeys = chunk.ToList();
            var found = await _db.IisRequestRaws.Where(x => chunkKeys.Contains(x.LineKey)).Select(x => x.LineKey).ToListAsync();
            foreach (var f in found) existing.Add(f);
        }
        foreach (var kv in byKey)
        {
            if (existing.Contains(kv.Key)) { skipped++; continue; }
            _db.IisRequestRaws.Add(kv.Value);
        }
        foreach (var r in noKey) _db.IisRequestRaws.Add(r);
        return skipped;
    }

    /// <summary>
    /// ULS 明细按 line_key 去重后【SqlBulkCopy 批量插入】（重发/spool 补传幂等）。返回跳过的重复数。
    /// 性能实测(2026-06-14)：EF MERGE 在共享繁忙实例上 ~70 行/秒(2000 行 30s)；改 SqlBulkCopy 后亚秒级。
    /// </summary>
    private async Task<int> DedupUlsAsync(List<UlsLogRaw> rows)
    {
        if (rows.Count == 0) return 0;
        var byKey = new Dictionary<string, UlsLogRaw>(StringComparer.Ordinal);
        var toInsert = new List<UlsLogRaw>();
        foreach (var r in rows)
        {
            if (string.IsNullOrEmpty(r.LineKey)) { toInsert.Add(r); continue; }
            if (!byKey.ContainsKey(r.LineKey)) byKey[r.LineKey] = r;
        }
        int skipped = rows.Count - byKey.Count - toInsert.Count;
        var existing = new HashSet<string>(StringComparer.Ordinal);
        foreach (var chunk in byKey.Keys.Chunk(1000))
        {
            var chunkKeys = chunk.ToList(); // 同上：数组不能进 EF 查询的 Contains
            var found = await _db.UlsLogRaws.Where(x => chunkKeys.Contains(x.LineKey)).Select(x => x.LineKey).ToListAsync();
            foreach (var f in found) existing.Add(f);
        }
        foreach (var kv in byKey)
        {
            if (existing.Contains(kv.Key)) { skipped++; continue; }
            toInsert.Add(kv.Value);
        }
        await BulkInsert.BulkInsertAsync(_db, toInsert);
        return skipped;
    }

    /// <summary>事件日志明细按 line_key 去重后【SqlBulkCopy 批量插入】（重发/spool 补传幂等）。返回跳过的重复数。</summary>
    private async Task<int> DedupEventLogAsync(List<EventLogRaw> rows)
    {
        if (rows.Count == 0) return 0;
        var byKey = new Dictionary<string, EventLogRaw>(StringComparer.Ordinal);
        var toInsert = new List<EventLogRaw>();
        foreach (var r in rows)
        {
            if (string.IsNullOrEmpty(r.LineKey)) { toInsert.Add(r); continue; }
            if (!byKey.ContainsKey(r.LineKey)) byKey[r.LineKey] = r;
        }
        int skipped = rows.Count - byKey.Count - toInsert.Count;
        var existing = new HashSet<string>(StringComparer.Ordinal);
        foreach (var chunk in byKey.Keys.Chunk(1000))
        {
            var chunkKeys = chunk.ToList(); // 同上：数组不能进 EF 查询的 Contains
            var found = await _db.EventLogRaws.Where(x => chunkKeys.Contains(x.LineKey)).Select(x => x.LineKey).ToListAsync();
            foreach (var f in found) existing.Add(f);
        }
        foreach (var kv in byKey)
        {
            if (existing.Contains(kv.Key)) { skipped++; continue; }
            toInsert.Add(kv.Value);
        }
        await BulkInsert.BulkInsertAsync(_db, toInsert);
        return skipped;
    }

    private bool Route(IngestItem item, HashSet<DateTime> dirtyBuckets, List<SpAuditEvent> auditEvents,
        List<SpViewAccess> viewRows, List<Request5minSummary> summaryRows, List<IisUserActivity5min> userActivityRows, List<IisRequestRaw> rawRows,
        List<UlsLogRaw> ulsRows, List<EventLogRaw> eventRows,
        AuthenticatedServerIdentity? authenticatedServer)
    {
        switch (item.Type?.ToLowerInvariant())
        {
            case "iis_request":
                var raw = Deserialize<IisRequestRaw>(item.Payload);
                if (authenticatedServer.HasValue) raw.ServerId = authenticatedServer.Value.ServerId;
                raw.IsAnomaly = IsAnomalous(raw); // 标记异常以做分级保留（正常行短留、异常行长留）
                rawRows.Add(raw); // 收集后统一按 line_key 去重插入（见 DedupIisAsync）
                dirtyBuckets.Add(FloorTo5Min(raw.RequestTime));
                return true;
            case "sp_audit":
                auditEvents.Add(Deserialize<SpAuditEvent>(item.Payload));
                return true;
            case "sp_view_access":
                viewRows.Add(Deserialize<SpViewAccess>(item.Payload));
                return true;
            case "request_5min":
                var summary = Deserialize<Request5minSummary>(item.Payload);
                if (authenticatedServer.HasValue)
                {
                    summary.ServerId = authenticatedServer.Value.ServerId;
                    summary.EnvironmentId = authenticatedServer.Value.EnvironmentId;
                }
                summaryRows.Add(summary);
                return true;
            case "iis_user_5min":
                var activity = Deserialize<IisUserActivity5min>(item.Payload);
                if (authenticatedServer.HasValue)
                {
                    activity.ServerId = authenticatedServer.Value.ServerId;
                    activity.EnvironmentId = authenticatedServer.Value.EnvironmentId;
                }
                userActivityRows.Add(activity);
                return true;
            case "server_perf":
                var perf = Deserialize<ServerPerf1min>(item.Payload);
                if (authenticatedServer.HasValue) perf.ServerId = authenticatedServer.Value.ServerId;
                _db.ServerPerfs.Add(perf);
                return true;
            case "sql_connection":
                _db.SqlConnections.Add(Deserialize<SqlConnection1min>(item.Payload));
                return true;
            case "sql_request":
                _db.SqlRequests.Add(Deserialize<SqlRequest1min>(item.Payload));
                return true;
            case "sql_wait":
                _db.SqlWaitDeltas.Add(Deserialize<SqlWaitDelta5min>(item.Payload));
                return true;
            case "sql_file_io":
                _db.SqlFileIos.Add(Deserialize<SqlFileIo1min>(item.Payload));
                return true;
            // —— 新增采集类型 ——
            case "event_log":
                var eventLog = Deserialize<EventLogRaw>(item.Payload);
                if (authenticatedServer.HasValue) eventLog.ServerId = authenticatedServer.Value.ServerId;
                eventRows.Add(eventLog); // 收集后统一按 line_key 去重（见 DedupEventLogAsync）
                return true;
            case "uls_log":
                var uls = Deserialize<UlsLogRaw>(item.Payload);
                if (authenticatedServer.HasValue) uls.ServerId = authenticatedServer.Value.ServerId;
                ulsRows.Add(uls); // 收集后统一按 line_key 去重（见 DedupUlsAsync）
                return true;
            case "app_pool":
                var appPool = Deserialize<AppPoolStatusRow>(item.Payload);
                if (authenticatedServer.HasValue) appPool.ServerId = authenticatedServer.Value.ServerId;
                _db.AppPoolStatuses.Add(appPool);
                return true;
            case "service_status":
                var service = Deserialize<WindowsServiceStatusRow>(item.Payload);
                if (authenticatedServer.HasValue) service.ServerId = authenticatedServer.Value.ServerId;
                _db.WindowsServiceStatuses.Add(service);
                return true;
            case "sql_deadlock":
                _db.SqlDeadlocks.Add(Deserialize<SqlDeadlock1min>(item.Payload));
                return true;
            case "sql_tempdb":
                _db.SqlTempDbs.Add(Deserialize<SqlTempDb1min>(item.Payload));
                return true;
            case "sql_backup":
                _db.SqlBackupHistories.Add(Deserialize<SqlBackupHistory>(item.Payload));
                return true;
            case "sql_top_query":
                _db.SqlTopQueries.Add(Deserialize<SqlTopQuery>(item.Payload));
                return true;
            case "sql_index_health":
                _db.SqlIndexHealths.Add(Deserialize<SqlIndexHealth>(item.Payload));
                return true;
            case "sql_ag_replica":
                _db.SqlAgReplicas.Add(Deserialize<SqlAgReplica>(item.Payload));
                return true;
            default:
                return false;
        }
    }

    private static T Deserialize<T>(JsonElement payload)
        => payload.Deserialize<T>(JsonOptions) ?? throw new InvalidOperationException("payload 反序列化失败");
}
