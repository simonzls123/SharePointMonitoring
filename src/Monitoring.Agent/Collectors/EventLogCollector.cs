using System.Diagnostics.Eventing.Reader;
using System.Runtime.Versioning;

namespace Monitoring.Agent.Collectors;

/// <summary>Event Log 条目(用于上传)。</summary>
public sealed class EventLogEntry
{
    public string LogName { get; set; } = string.Empty;
    public int EventId { get; set; }
    public string? Provider { get; set; }
    public byte Level { get; set; } // 1=Critical, 2=Error, 3=Warning
    public DateTime TimeCreatedUtc { get; set; }
    public string? MachineName { get; set; }
    public string? Message { get; set; }
    public string? CorrelationActivityId { get; set; }
    /// <summary>幂等键要素（Channel+EventRecordId，R3）。</summary>
    public long RecordId { get; set; }
}

/// <summary>Event Log 增量游标。</summary>
public sealed class EventLogCursor
{
    public string LogName { get; set; } = string.Empty;
    public DateTime LastReadUtc { get; set; }
    public long LastEventRecordId { get; set; }
}

/// <summary>
/// Windows Event Log 增量采集(设计文档 7.1.8)。
/// 只采 Warning(3) / Error(2) / Critical(1) 级别。
/// 用 EventRecordId 单调递增特性做增量；R3：首次启用只回读最近 3 天；检测日志清空后 RecordId 回退并安全重建游标。
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class EventLogCollector
{
    /// <summary>首次启用最多回读天数（总 PRD v2 11.3）。</summary>
    public static readonly TimeSpan InitialLookback = TimeSpan.FromDays(3);

    /// <summary>读取一个日志的增量条目。Levels: 1=Critical, 2=Error, 3=Warning。</summary>
    public IReadOnlyList<EventLogEntry> ReadIncremental(string logName, EventLogCursor cursor, int maxEvents = 500)
    {
        var results = new List<EventLogEntry>();
        // R3：首次（无游标）只回读最近 3 天，防止初次部署无界扫描历史日志。
        //
        // 现场缺陷（2026-09-22）：这里原来写的是 `(TimeCreated >= '...')` —— 拿**元素本身**跟字符串比较，
        // XPath 里 TimeCreated 元素没有文本值（时间在它的 SystemTime 属性上），条件**恒为假**：
        //   元素写法 (TimeCreated >= '…')            → 0 条
        //   属性写法 TimeCreated[@SystemTime >= '…'] → 200 条（同一台机、同一时间窗，真机对照）
        // 后果：首次读取永远 0 条 → 游标 LastEventRecordId 永远是 0 → 每次都走"首次"分支 →
        // Windows 事件日志模块**永久一条都采不到**（配置里还是 Enabled，界面上只显示这个模块没数据）。
        // 修法：改成比较 TimeCreated 的 @SystemTime 属性；小数位 3 位或 7 位都可用，这里保留 3 位（MSDN 示例写法）。
        var firstRead = cursor.LastEventRecordId <= 0;
        var since = firstRead ? DateTime.UtcNow - InitialLookback : DateTime.MinValue;
        var query = firstRead
            ? $"*[System[(Level=1 or Level=2 or Level=3) and (EventRecordID > 0) and TimeCreated[@SystemTime >= '{since:yyyy-MM-ddTHH:mm:ss.fffZ}']]]"
            : $"*[System[(Level=1 or Level=2 or Level=3) and (EventRecordID > {cursor.LastEventRecordId})]]";

        try
        {
            var elq = new EventLogQuery(logName, PathType.LogName, query) { ReverseDirection = false };
            using var reader = new EventLogReader(elq);
            EventRecord? rec;
            while ((rec = reader.ReadEvent()) != null && results.Count < maxEvents)
            {
                try
                {
                    var msg = SafeFormat(rec);
                    results.Add(new EventLogEntry
                    {
                        LogName = logName,
                        EventId = rec.Id,
                        Provider = rec.ProviderName,
                        Level = rec.Level.GetValueOrDefault(),
                        TimeCreatedUtc = (rec.TimeCreated ?? DateTime.UtcNow).ToUniversalTime(),
                        MachineName = rec.MachineName,
                        Message = msg?.Length > 4000 ? msg.Substring(0, 4000) : msg,
                        CorrelationActivityId = rec.ActivityId?.ToString(),
                        RecordId = rec.RecordId ?? 0
                    });
                    if (rec.RecordId.HasValue && rec.RecordId.Value > cursor.LastEventRecordId)
                        cursor.LastEventRecordId = rec.RecordId.Value;
                }
                finally { rec.Dispose(); }
            }

            // R3：非首次且本次无新事件时，探测日志是否被清空（RecordId 回退到 0 重新开始）。
            // 若当前最大 RecordId 小于已记录游标，说明日志被清空，重建游标下次以 3 天窗口重采，避免永久漏采。
            if (!firstRead && results.Count == 0 && cursor.LastEventRecordId > 0)
            {
                var maxId = ProbeMaxRecordId(logName);
                if (maxId > 0 && maxId < cursor.LastEventRecordId)
                {
                    cursor.LastEventRecordId = 0;
                    cursor.LastReadUtc = DateTime.UtcNow;
                }
            }
        }
        catch (EventLogNotFoundException) { /* 日志名不存在,忽略 */ }
        catch (UnauthorizedAccessException) { /* 安全日志权限不足,跳过 */ }

        cursor.LastReadUtc = DateTime.UtcNow;
        cursor.LogName = logName;
        return results;
    }

    /// <summary>探测日志当前最大 EventRecordId（清空检测用）。</summary>
    private static long ProbeMaxRecordId(string logName)
    {
        try
        {
            const string query = "*[System[(EventRecordID > 0)]]";
            var elq = new EventLogQuery(logName, PathType.LogName, query) { ReverseDirection = true };
            using var reader = new EventLogReader(elq);
            using var rec = reader.ReadEvent();
            return rec?.RecordId ?? 0;
        }
        catch { return 0; }
    }

    /// <summary>采集典型 SharePoint/IIS 关注的日志。</summary>
    public IReadOnlyList<EventLogEntry> ReadDefault(Dictionary<string, EventLogCursor> cursors)
    {
        var all = new List<EventLogEntry>();
        var names = new[] { "Application", "System", "Microsoft-Windows-IIS-Configuration/Operational", "Microsoft-Windows-IIS-Logging/Logs" };
        foreach (var name in names)
        {
            if (!cursors.TryGetValue(name, out var cur))
            {
                cur = new EventLogCursor { LogName = name };
                cursors[name] = cur;
            }
            all.AddRange(ReadIncremental(name, cur));
        }
        return all;
    }

    private static string? SafeFormat(EventRecord rec)
    {
        try { return rec.FormatDescription(); }
        catch { return null; }
    }
}
