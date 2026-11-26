using System;
using System.Collections.Generic;
using Archive.Core.Scan;

namespace Archive.Core.Access
{
    /// <summary>一条 SharePoint 审计条目（与 SOM 类型解耦，便于单测）。</summary>
    public sealed class AuditAccessEntry
    {
        public string? SiteUrl { get; set; }
        /// <summary>文档 server-relative URL（SPAuditEntry.DocLocation）。</summary>
        public string? DocLocation { get; set; }
        /// <summary>事件类型：View / Update / CheckOut / CheckIn / Delete / Move / Copy / SecRoleBindUpdate…</summary>
        public string EventType { get; set; } = string.Empty;
        public string? UserLogin { get; set; }
        public DateTime OccurredUtc { get; set; }
        public int? ItemId { get; set; }
    }

    /// <summary>
    /// 把 SharePoint 审计条目折叠成"按文档"的访问热度（PRD v3 R3，SPAudit 源）。
    /// 与 IIS 源共用同一输出模型（DocAccessSummary），中心侧合并时取较晚/取较大，天然兼容。
    /// 事件映射：View → 读；Update/CheckOut/CheckIn/Delete/Move/Copy/权限变更 → 写。
    /// 噪声：系统账号（SHAREPOINT\\system 等）、匿名、系统路径、非文档目标（列表/站点级条目）。
    /// </summary>
    public sealed class AuditAccessAggregator
    {
        private static readonly HashSet<string> ViewEvents = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "View", "ViewPage" };

        private static readonly HashSet<string> WriteEvents = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Update", "CheckOut", "CheckIn", "UndoCheckOut", "Delete", "Recycle", "Move", "Copy",
            "MoveFrom", "MoveTo", "CopyFrom", "CopyTo", "SecRoleBindUpdate", "SecRoleBindBreak",
            "SecRoleBindInherit", "SecGroupCreate", "SecGroupDelete", "SecGroupMemberAdd", "SecGroupMemberDelete"
        };

        private static readonly HashSet<string> NoiseAccounts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "SHAREPOINT\\system", "NT AUTHORITY\\system", "SYSTEM", "SHAREPOINT\\farm" };

        private static readonly HashSet<string> StaticExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { ".js", ".css", ".png", ".jpg", ".jpeg", ".gif", ".ico", ".svg", ".woff", ".woff2", ".ttf", ".map", ".webp" };

        private readonly Dictionary<string, DocAccessSummary> _documents = new Dictionary<string, DocAccessSummary>(StringComparer.OrdinalIgnoreCase);
        private readonly DateTime _nowUtc;
        private readonly string _siteUrl;

        public AuditAccessAggregator(DateTime nowUtc, string siteUrl)
        {
            _nowUtc = nowUtc;
            _siteUrl = siteUrl ?? string.Empty;
        }

        /// <summary>带历史累计状态（增量采集叠加，保证中心 max-合并语义正确）。</summary>
        public AuditAccessAggregator(DateTime nowUtc, string siteUrl, IEnumerable<DocAccessSummary>? seed)
            : this(nowUtc, siteUrl)
        {
            if (seed == null) return;
            foreach (var s in seed)
            {
                if (s == null || string.IsNullOrWhiteSpace(s.DocUrlNorm)) continue;
                if (string.IsNullOrWhiteSpace(s.Sources)) s.Sources = "Audit";
                else if (s.Sources!.IndexOf("Audit", StringComparison.OrdinalIgnoreCase) < 0) s.Sources += ",Audit";
                s.UpdatedAt = _nowUtc;
                _documents[s.DocUrlNorm] = s;
            }
        }

        public int Accepted { get; private set; }
        public int SkippedNoise { get; private set; }
        public int SkippedNotDocument { get; private set; }
        public int SkippedUnknownEvent { get; private set; }

        public void Add(AuditAccessEntry entry)
        {
            if (entry == null) return;
            var isView = ViewEvents.Contains(entry.EventType);
            var isWrite = WriteEvents.Contains(entry.EventType);
            if (!isView && !isWrite) { SkippedUnknownEvent++; return; }
            if (string.IsNullOrWhiteSpace(entry.UserLogin) || NoiseAccounts.Contains(entry.UserLogin!.Trim()))
            { SkippedNoise++; return; }
            if (string.IsNullOrWhiteSpace(entry.DocLocation)) { SkippedNotDocument++; return; }

            var url = AccessUrlNormalizer.NormalizeForSite(_siteUrl, entry.DocLocation);
            if (url.Length == 0 || SharePointSystemPathFilter.IsSystemPath(url) || IsStatic(url) || !LooksLikeDocument(url))
            { SkippedNotDocument++; return; }

            if (!_documents.TryGetValue(url, out var sum))
            {
                sum = new DocAccessSummary { SiteUrl = _siteUrl, DocUrlNorm = url, Sources = "Audit", UpdatedAt = _nowUtc };
                _documents[url] = sum;
            }

            if (sum.LastAccessUtc == null || entry.OccurredUtc > sum.LastAccessUtc) sum.LastAccessUtc = entry.OccurredUtc;
            if (isWrite)
            {
                if (sum.LastWriteUtc == null || entry.OccurredUtc > sum.LastWriteUtc) sum.LastWriteUtc = entry.OccurredUtc;
            }
            else
            {
                if (sum.LastViewUtc == null || entry.OccurredUtc > sum.LastViewUtc) sum.LastViewUtc = entry.OccurredUtc;
            }

            var age = (_nowUtc - entry.OccurredUtc).TotalDays;
            if (age <= 30) sum.AccessCount30d++;
            if (age <= 180) sum.AccessCount180d++;
            if (age <= 365) sum.AccessCount365d++;
            Accepted++;
        }

        public IReadOnlyCollection<DocAccessSummary> Build() => _documents.Values;

        private static bool IsStatic(string url)
        {
            var dot = url.LastIndexOf('.');
            if (dot < 0 || dot == url.Length - 1) return false;
            return StaticExtensions.Contains(url.Substring(dot));
        }

        private static bool LooksLikeDocument(string url)
        {
            var slash = url.LastIndexOf('/');
            var leaf = slash >= 0 ? url.Substring(slash + 1) : url;
            if (leaf.Length == 0) return false;
            var dot = leaf.LastIndexOf('.');
            return dot > 0 && dot < leaf.Length - 1;
        }
    }
}
