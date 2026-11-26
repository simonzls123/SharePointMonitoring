using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Archive.Core.Access
{
    /// <summary>
    /// 访问汇总的本地累计状态（PRD v3 R3）：按站点保存上次推送的累计汇总，
    /// 供增量采集叠加新事件，避免"只推增量导致中心取较大值后计数倒退"。
    /// </summary>
    public sealed class DocAccessStateStore
    {
        public Dictionary<string, List<DocAccessSummary>> Sites { get; set; }
            = new Dictionary<string, List<DocAccessSummary>>(StringComparer.OrdinalIgnoreCase);

        /// <summary>站点首次采集时间（审计源的可信起点）。</summary>
        public Dictionary<string, DateTime> FirstCollectedUtc { get; set; }
            = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// 用户级访问热度累计状态（用户+文档+天）。
        ///
        /// 与文档级同一套语义：**推送累计值、中心取较大值**，因此重传/重读不会把计数翻倍
        /// （现场踩过：增量推送 + 失败重传会让"访问次数"翻倍）。
        /// 只保留最近 35 天，避免状态文件无限增长。
        /// </summary>
        public Dictionary<string, List<DocUserAccessSummary>> SiteUserAccess { get; set; }
            = new Dictionary<string, List<DocUserAccessSummary>>(StringComparer.OrdinalIgnoreCase);

        public IReadOnlyList<DocAccessSummary> ForSite(string siteUrl)
            => Sites.TryGetValue(siteUrl ?? string.Empty, out var list) ? list : new List<DocAccessSummary>();

        public IReadOnlyList<DocUserAccessSummary> UserAccessForSite(string siteUrl)
            => SiteUserAccess.TryGetValue(siteUrl ?? string.Empty, out var list) ? list : new List<DocUserAccessSummary>();

        public void UpdateSite(string siteUrl, IEnumerable<DocAccessSummary> docs, DateTime nowUtc)
        {
            var site = siteUrl ?? string.Empty;
            Sites[site] = docs.ToList();
            if (!FirstCollectedUtc.ContainsKey(site)) FirstCollectedUtc[site] = nowUtc;
        }

        public void UpdateSiteUserAccess(string siteUrl, IEnumerable<DocUserAccessSummary> rows, DateTime nowUtc)
        {
            var site = siteUrl ?? string.Empty;
            var cutoff = nowUtc.AddDays(-35).Date;
            SiteUserAccess[site] = rows.Where(r => r != null && r.AccessDate >= cutoff).ToList();
        }

        public static DocAccessStateStore Load(string? path)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                {
                    var json = File.ReadAllText(path!);
                    var s = JsonSerializer.Deserialize<DocAccessStateStore>(json,
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                    if (s != null) return s;
                }
            }
            catch { /* 状态损坏 → 从零开始（安全方向：多读不会少读） */ }
            return new DocAccessStateStore();
        }

        public void Save(string? path)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(path)) return;
                var dir = Path.GetDirectoryName(path!);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir!);
                File.WriteAllText(path!, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch { }
        }
    }
}
