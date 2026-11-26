using System.Globalization;
using Monitoring.Domain.Models;

namespace Monitoring.Domain.Collection;

/// <summary>
/// IIS W3C 扩展日志解析器。对应设计文档 7.1.2 / 7.1.3。
/// 逐行解析，#Fields 行定义字段顺序，数据行按字段位置取值，"-" 表示空值。
/// 不一次性加载整个文件（流式读取由 Agent 负责，此处只做单行解析）。
/// </summary>
public sealed class IisLogParser
{
    private static readonly char[] Separator = { ' ' };

    /// <summary>
    /// 解析 "#Fields: date time cs-method ..." 行，返回「规范化字段名 -> 列索引」映射。
    /// </summary>
    public IReadOnlyDictionary<string, int> ParseFieldsHeader(string headerLine)
    {
        if (headerLine is null) throw new ArgumentNullException(nameof(headerLine));

        var content = headerLine.TrimStart();
        const string prefix = "#Fields:";
        if (content.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            content = content.Substring(prefix.Length);
        }

        var fields = content.Split(Separator, StringSplitOptions.RemoveEmptyEntries);
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < fields.Length; i++)
        {
            map[NormalizeFieldName(fields[i])] = i;
        }

        return map;
    }

    /// <summary>判断是否为注释行（# 开头且非数据）。</summary>
    public static bool IsCommentLine(string line) =>
        string.IsNullOrEmpty(line) || line[0] == '#';

    /// <summary>判断是否为字段定义行。</summary>
    public static bool IsFieldsHeader(string line) =>
        line is not null && line.TrimStart().StartsWith("#Fields:", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 解析一条数据行。解析失败（字段缺失、列数不足）返回 null，由调用方记录并跳过。
    /// </summary>
    public IisLogRecord? TryParse(string line, IReadOnlyDictionary<string, int> fieldMap)
    {
        if (string.IsNullOrWhiteSpace(line) || IsCommentLine(line)) return null;
        if (fieldMap is null || fieldMap.Count == 0) return null;

        var parts = line.Split(Separator, StringSplitOptions.RemoveEmptyEntries);

        var record = new IisLogRecord
        {
            ServerIp = GetString(parts, fieldMap, "s-ip"),
            Method = GetString(parts, fieldMap, "cs-method") ?? string.Empty,
            Host = GetString(parts, fieldMap, "cs-host") ?? string.Empty,
            UriStem = GetString(parts, fieldMap, "cs-uri-stem") ?? string.Empty,
            UriQuery = GetString(parts, fieldMap, "cs-uri-query"),
            Port = GetInt(parts, fieldMap, "s-port"),
            // 归一化声明编码用户名（i:0#.w|domain\user → domain\user）
            Username = ClaimsUserNormalizer.Normalize(GetString(parts, fieldMap, "cs-username")),
            ClientIp = GetString(parts, fieldMap, "c-ip"),
            UserAgent = GetString(parts, fieldMap, "cs-user-agent"),
            Referer = GetString(parts, fieldMap, "cs-referer"),
            StatusCode = GetInt(parts, fieldMap, "sc-status") ?? 0,
            SubStatus = GetInt(parts, fieldMap, "sc-substatus") ?? 0,
            Win32Status = GetLong(parts, fieldMap, "sc-win32-status") ?? 0,
            BytesSent = GetLong(parts, fieldMap, "sc-bytes") ?? 0,
            BytesReceived = GetLong(parts, fieldMap, "cs-bytes") ?? 0,
            TimeTakenMs = GetInt(parts, fieldMap, "time-taken") ?? 0,
        };

        record.RequestTimeUtc = ParseDateTime(
            GetString(parts, fieldMap, "date"),
            GetString(parts, fieldMap, "time"));

        // 至少要有 URL 路径才算有效请求
        if (string.IsNullOrEmpty(record.UriStem)) return null;

        return record;
    }

    /// <summary>
    /// 规范化字段名：cs(User-Agent) -> cs-user-agent，统一小写。
    /// </summary>
    internal static string NormalizeFieldName(string field)
    {
        field = field.Trim().ToLowerInvariant();

        // 形如 cs(user-agent) / cs(host) / cs(referer) / cs(cookie)
        var open = field.IndexOf('(');
        if (open > 0 && field.EndsWith(")", StringComparison.Ordinal))
        {
            var prefix = field.Substring(0, open);          // cs / sc
            var inner = field.Substring(open + 1, field.Length - open - 2); // user-agent
            return prefix + "-" + inner;
        }

        return field;
    }

    private static string? GetString(string[] parts, IReadOnlyDictionary<string, int> map, string field)
    {
        if (!map.TryGetValue(field, out var idx) || idx >= parts.Length) return null;
        var value = parts[idx];
        return value == "-" ? null : value;
    }

    private static int? GetInt(string[] parts, IReadOnlyDictionary<string, int> map, string field)
    {
        var s = GetString(parts, map, field);
        return s is not null && int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null;
    }

    private static long? GetLong(string[] parts, IReadOnlyDictionary<string, int> map, string field)
    {
        var s = GetString(parts, map, field);
        return s is not null && long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null;
    }

    private static DateTime ParseDateTime(string? date, string? time)
    {
        if (date is null) return default;
        var text = time is null ? date : date + " " + time;
        var formats = new[]
        {
            "yyyy-MM-dd HH:mm:ss",
            "yyyy-MM-dd HH:mm:ss.fff",
            "yyyy-MM-dd",
        };
        return DateTime.TryParseExact(text, formats, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dt)
            ? DateTime.SpecifyKind(dt, DateTimeKind.Utc)
            : default;
    }
}
