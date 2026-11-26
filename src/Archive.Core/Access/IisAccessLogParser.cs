using System;
using System.Collections.Generic;

namespace Archive.Core.Access
{
    /// <summary>一条 IIS 访问事件（W3C 扩展日志）。</summary>
    public sealed class IisAccessEvent
    {
        public DateTime OccurredUtc { get; set; }
        public string Method { get; set; } = string.Empty;
        public string UriStem { get; set; } = string.Empty;
        public string? UserName { get; set; }
        public int Status { get; set; }
        public string? UserAgent { get; set; }
        public int TimeTakenMs { get; set; }

        private static readonly HashSet<string> WriteMethods = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "PUT", "POST", "DELETE", "PROPPATCH", "MOVE", "COPY", "MKCOL", "LOCK", "UNLOCK" };

        public bool IsWrite => WriteMethods.Contains(Method);

        /// <summary>成功访问（2xx/3xx）：失败请求（401/404/500…）不计入访问热度。</summary>
        public bool IsSuccessful => Status >= 200 && Status < 400;
    }

    /// <summary>
    /// IIS W3C 日志解析（PRD v3 R3）。字段顺序不写死——按 `#Fields:` 头动态映射，
    /// 因为不同农场的 IIS 日志字段配置不同（实测农场为 date time s-ip cs-method cs-uri-stem …）。
    /// </summary>
    public static class IisAccessLogParser
    {
        public static bool TryParseHeader(string? line, out string[] fields)
        {
            fields = Array.Empty<string>();
            if (string.IsNullOrWhiteSpace(line)) return false;
            var s = line!.Trim();
            if (!s.StartsWith("#Fields:", StringComparison.OrdinalIgnoreCase)) return false;
            fields = s.Substring("#Fields:".Length).Trim()
                .Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            return fields.Length > 0;
        }

        public static bool TryParseLine(string? line, string[] fields, out IisAccessEvent? ev)
        {
            ev = null;
            if (string.IsNullOrWhiteSpace(line) || fields == null || fields.Length == 0) return false;
            var s = line!.Trim();
            if (s.Length == 0 || s[0] == '#') return false;

            var parts = s.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < fields.Length - 2) return false;   // 容忍尾部字段缺失

            string? date = null, time = null, method = null, uri = null, user = null, ua = null;
            var status = 0; var timeTaken = 0;
            for (var i = 0; i < fields.Length && i < parts.Length; i++)
            {
                switch (fields[i].ToLowerInvariant())
                {
                    case "date": date = parts[i]; break;
                    case "time": time = parts[i]; break;
                    case "cs-method": method = parts[i]; break;
                    case "cs-uri-stem": uri = parts[i]; break;
                    case "cs-username": user = parts[i]; break;
                    case "cs(user-agent)": ua = parts[i]; break;
                    case "sc-status": int.TryParse(parts[i], out status); break;
                    case "time-taken": int.TryParse(parts[i], out timeTaken); break;
                }
            }
            if (date == null || time == null || method == null || uri == null) return false;
            if (!DateTime.TryParse(date + " " + time, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
                    out var occurred)) return false;

            ev = new IisAccessEvent
            {
                OccurredUtc = occurred,
                Method = method,
                UriStem = uri,
                UserName = Eq(user, "-") ? null : user,
                Status = status,
                UserAgent = Eq(ua, "-") ? null : ua?.Replace('+', ' '),
                TimeTakenMs = timeTaken
            };
            return true;
        }

        private static bool Eq(string? a, string b) => string.Equals(a, b, StringComparison.Ordinal);
    }
}
