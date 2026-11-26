using System;
using System.Collections.Generic;
using System.Globalization;

namespace Archive.Core.Scheduling
{
    /// <summary>
    /// 执行窗口（PRD v3 R6）：只允许在配置时段内领取/执行归档任务。
    /// 支持：
    ///  - 空 / "全天" / "00:00-24:00" → 不限制；
    ///  - 多段逗号分隔：`22:00-06:00,12:00-13:00`；
    ///  - 跨夜段：`22:00-06:00`（结束时间小于开始时间表示跨天）；
    ///  - 非法配置 → 视为"全天"并返回解析错误信息（宁可执行也不能凭空停摆，错误会被上层记日志）。
    /// </summary>
    public sealed class ExecutionWindow
    {
        private readonly List<(TimeSpan Start, TimeSpan End)> _ranges = new List<(TimeSpan, TimeSpan)>();

        public bool IsUnrestricted => _ranges.Count == 0;
        public string? ParseError { get; private set; }

        public static ExecutionWindow Parse(string? text)
        {
            var window = new ExecutionWindow();
            if (string.IsNullOrWhiteSpace(text)) return window;
            var t = text!.Trim();
            if (string.Equals(t, "全天", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(t, "all", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(t, "always", StringComparison.OrdinalIgnoreCase)) return window;

            foreach (var part in t.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var seg = part.Trim();
                if (seg.Length == 0) continue;
                var dash = seg.IndexOf('-');
                if (dash <= 0 || dash >= seg.Length - 1)
                {
                    window.ParseError = "无法解析时间段：" + seg;
                    window._ranges.Clear();
                    return window;   // 非法 → 全天（不阻断执行），但记录原因
                }
                if (!TryParseTime(seg.Substring(0, dash), out var start) || !TryParseTime(seg.Substring(dash + 1), out var end))
                {
                    window.ParseError = "无法解析时间：" + seg;
                    window._ranges.Clear();
                    return window;
                }
                if (start == end && start == TimeSpan.Zero) return window;      // 00:00-00:00 视为全天
                if (start == end && end == TimeSpan.FromHours(24)) return window; // 00:00-24:00
                if (start == TimeSpan.Zero && end == TimeSpan.FromHours(24)) return window;   // 覆盖全天
                window._ranges.Add((start, end));
            }
            return window;
        }

        /// <summary>给定本地时间是否在窗口内。</summary>
        public bool IsOpen(DateTime nowLocal)
        {
            if (IsUnrestricted) return true;
            var t = nowLocal.TimeOfDay;
            foreach (var (start, end) in _ranges)
            {
                if (start <= end)
                {
                    if (t >= start && t < end) return true;
                }
                else // 跨夜
                {
                    if (t >= start || t < end) return true;
                }
            }
            return false;
        }

        /// <summary>距离窗口下一次开启的时间（用于等待；全天返回 0）。</summary>
        public TimeSpan TimeUntilNextOpen(DateTime nowLocal)
        {
            if (IsUnrestricted || IsOpen(nowLocal)) return TimeSpan.Zero;
            var t = nowLocal.TimeOfDay;
            var best = TimeSpan.FromDays(1);
            foreach (var (start, _) in _ranges)
            {
                var delta = start - t;
                if (delta <= TimeSpan.Zero) delta += TimeSpan.FromDays(1);
                if (delta < best) best = delta;
            }
            return best;
        }

        private static bool TryParseTime(string s, out TimeSpan value)
        {
            value = TimeSpan.Zero;
            var parts = s.Trim().Split(':');
            if (parts.Length != 2) return false;
            if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var h)) return false;
            if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var m)) return false;
            if (h < 0 || h > 24 || m < 0 || m > 59) return false;
            value = TimeSpan.FromHours(h) + TimeSpan.FromMinutes(m);
            return true;
        }
    }
}
