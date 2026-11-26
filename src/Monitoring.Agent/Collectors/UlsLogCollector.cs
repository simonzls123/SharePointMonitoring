using System.Security.Cryptography;
using System.Text;

namespace Monitoring.Agent.Collectors;

/// <summary>ULS 日志条目(经聚合/脱敏)。</summary>
public sealed class UlsLogEntry
{
    public DateTime TimestampUtc { get; set; }
    public string? Process { get; set; }
    public string? Product { get; set; }
    public string? Category { get; set; }
    public string? Level { get; set; }      // Unexpected / Error / Critical
    public string? CorrelationId { get; set; }
    public string? Message { get; set; }    // 截断 4000 字符
    public string? ServerName { get; set; }
    public int OccurrenceCount { get; set; } = 1;
}

/// <summary>ULS 文件游标。</summary>
public sealed class UlsLogCursor
{
    public string LogFile { get; set; } = string.Empty;
    public long Position { get; set; }
    public DateTime LastReadUtc { get; set; }
    /// <summary>最近一条已扫描 ULS 记录的时间，用于估算游标延迟（包括被级别过滤的行）。</summary>
    public DateTime? LastRecordUtc { get; set; }
}

/// <summary>一个有界 ULS 读取批次及其精确字节进度。</summary>
public sealed class UlsLogReadResult
{
    public IReadOnlyList<UlsLogEntry> Entries { get; init; } = Array.Empty<UlsLogEntry>();
    public int LinesRead { get; init; }
    public long BytesConsumed { get; init; }
    public long NewPosition { get; init; }
    public long FileLength { get; init; }
    public bool RotationDetected { get; init; }
    public DateTime? LastRecordUtc { get; init; }
    public bool HasMore => NewPosition < FileLength;
}

/// <summary>
/// SharePoint ULS 日志增量采集(设计文档 7.2.10)。
/// 默认只采 Unexpected/Critical/Error/Monitorable（可配置 AgentOptions.UlsLevels）；
/// 同一(CorrelationId, Category, Message hash)短时间内合并计数。
/// 流式逐行读取,FileShare.ReadWrite 允许 SP 并发写;不一次性加载整个文件。
/// 真实环境实测(2026-06-14, 139 农场)：Level 列只出现 Medium(91.9%)/Monitorable/High/Unexpected，
/// Medium=常规详细日志(已丢)、High=常规 verbosity(默认也丢，曾是保留量大头)、Monitorable/Unexpected=真信号。
/// 列序：Timestamp,Process,TID,Area,Category,EventID,Level,Message,Correlation；
/// 其中 Area(fields[3]) 即承载 Product 语义(如 "SharePoint Foundation")，故映射到 Product 列。
/// </summary>
public sealed class UlsLogCollector
{
    /// <summary>默认采集级别：真错误/健康类（去掉 High/Medium 等常规 verbosity 噪声）。</summary>
    public static readonly string[] DefaultLevels = { "Unexpected", "Critical", "Error", "Monitorable" };
    private static readonly HashSet<string> DefaultLevelSet = new(DefaultLevels, StringComparer.OrdinalIgnoreCase);

    private readonly HashSet<string> _levels;
    private readonly IisLogReader _lineReader = new();

    /// <summary>levels=null 或空 时用默认集（Unexpected/Critical/Error/Monitorable）。</summary>
    public UlsLogCollector(IEnumerable<string>? levels = null)
        => _levels = (levels != null && levels.Any())
            ? new HashSet<string>(levels, StringComparer.OrdinalIgnoreCase)
            : DefaultLevelSet;

    /// <summary>
    /// 解析单行 ULS:Timestamp,Process,TID,Area,Category,EventID,Level,Message,Correlation。
    /// levels=null 时用默认集（便于单测直接调用静态方法）。
    /// </summary>
    internal static UlsLogEntry? ParseLine(string line, ISet<string>? levels = null)
    {
        if (string.IsNullOrWhiteSpace(line) || line.StartsWith("Timestamp", StringComparison.OrdinalIgnoreCase))
            return null;

        var fields = SplitUls(line);
        return ParseFields(fields, levels ?? DefaultLevelSet);
    }

    private static UlsLogEntry? ParseFields(string[] fields, ISet<string> levels)
    {
        if (fields.Length < 8) return null;

        var level = fields[6].Trim();
        if (!levels.Contains(level)) return null;

        var ts = ParseTimestamp(fields) ?? DateTime.UtcNow;

        var message = fields[7].Trim();
        if (message.Length > 4000) message = message.Substring(0, 4000);

        return new UlsLogEntry
        {
            TimestampUtc = ts.ToUniversalTime(),
            Process = fields[1].Trim(),
            Product = fields[3].Trim(),
            Category = fields[4].Trim(),
            Level = level,
            CorrelationId = fields.Length >= 9 ? fields[8].Trim() : null,
            Message = message
        };
    }

    /// <summary>读取一个 ULS 文件的增量,合并去重短时间内重复条目。</summary>
    public IReadOnlyList<UlsLogEntry> ReadIncremental(string path, UlsLogCursor cursor, int maxLines = 5000)
        => ReadIncrementalWithResult(path, cursor, maxLines).Entries;

    /// <summary>
    /// 精确字节游标、部分行安全的 ULS 有界读取。每次只保留一个批次的过滤结果，调用方可逐文件上传并提交游标。
    /// </summary>
    public UlsLogReadResult ReadIncrementalWithResult(string path, UlsLogCursor cursor, int maxLines = 5000)
    {
        var results = new Dictionary<string, UlsLogEntry>(StringComparer.Ordinal);

        if (!File.Exists(path)) return new UlsLogReadResult();

        var batch = _lineReader.ReadBatch(path, cursor.Position, maxLines);
        DateTime? lastRecordUtc = cursor.LastRecordUtc;
        foreach (var line in batch.Lines)
        {
            if (string.IsNullOrWhiteSpace(line) || line.StartsWith("Timestamp", StringComparison.OrdinalIgnoreCase))
                continue;

            var fields = SplitUls(line);
            var recordUtc = ParseTimestamp(fields);
            if (recordUtc.HasValue && (!lastRecordUtc.HasValue || recordUtc.Value > lastRecordUtc.Value))
                lastRecordUtc = recordUtc.Value;

            var entry = ParseFields(fields, _levels);
            if (entry == null) continue;
            entry.ServerName = Environment.MachineName;

            var key = $"{entry.CorrelationId}|{entry.Category}|{HashShort(entry.Message)}";
            if (results.TryGetValue(key, out var existing))
            {
                existing.OccurrenceCount++;
            }
            else
            {
                results[key] = entry;
            }
        }

        cursor.Position = batch.NewPosition;
        cursor.LastReadUtc = DateTime.UtcNow;
        cursor.LogFile = path;
        cursor.LastRecordUtc = lastRecordUtc;

        return new UlsLogReadResult
        {
            Entries = results.Values.ToList(),
            LinesRead = batch.Lines.Count,
            BytesConsumed = batch.BytesConsumed,
            NewPosition = batch.NewPosition,
            FileLength = batch.FileLength,
            RotationDetected = batch.RotationDetected,
            LastRecordUtc = lastRecordUtc
        };
    }

    /// <summary>枚举 ULS 目录中所有 .log 并增量读取。</summary>
    public IReadOnlyList<UlsLogEntry> ReadDirectory(string ulsDirectory, Dictionary<string, UlsLogCursor> cursors, int maxLinesPerFile = 5000)
    {
        var all = new List<UlsLogEntry>();
        if (!Directory.Exists(ulsDirectory)) return all;
        foreach (var f in Directory.EnumerateFiles(ulsDirectory, "*.log"))
        {
            if (!cursors.TryGetValue(f, out var cur))
            {
                cur = new UlsLogCursor { LogFile = f };
                cursors[f] = cur;
            }
            all.AddRange(ReadIncremental(f, cur, maxLinesPerFile));
        }
        return all;
    }

    private static string HashShort(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        using var sha = SHA256.Create();
        var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(s));
        return Convert.ToHexString(bytes).Substring(0, 16);
    }

    /// <summary>ULS 字段用 Tab 分隔。</summary>
    internal static string[] SplitUls(string line) => line.Split('\t');

    private static DateTime? ParseTimestamp(string[] fields)
    {
        if (fields.Length == 0 || !DateTime.TryParse(fields[0].Trim(), out var value)) return null;
        return value.ToUniversalTime();
    }
}
