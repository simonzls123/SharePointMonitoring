using System;
using System.Collections.Generic;
using Archive.Core.Scan;

namespace Archive.Core.Access
{
    /// <summary>
    /// 把 IIS/审计访问事件折叠成"按文档"的访问热度汇总（PRD v3 R3）。
    /// 噪声过滤（重要）：
    ///  - 匿名请求（无 cs-username）不计入——不代表具体人的访问；
    ///  - 自动化客户端（爬网/搜索/迁移工具/PowerShell/脚本）不计入——实测农场 IIS 日志里大量
    ///    `Insight.SharePoint.Migration.SourceScanner` 这类自动化流量，若计入会让"冷数据"永远不冷；
    ///  - 失败请求（≥400）不计入；
    ///  - SharePoint 系统路径与静态资源（.js/.css/.png/.gif/.ico/.woff 等）不计入。
    /// </summary>
    public sealed class DocAccessAggregator
    {
        private static readonly string[] AutomationMarkers =
        {
            "bot", "crawler", "spider", "search", "migration", "scanner", "powershell",
            "curl", "wget", "python", "monitoring", "agent", "insight.sharepoint"
        };

        private static readonly HashSet<string> StaticExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { ".js", ".css", ".png", ".jpg", ".jpeg", ".gif", ".ico", ".svg", ".woff", ".woff2", ".ttf", ".map", ".webp" };

        private readonly Dictionary<string, DocAccessSummary> _documents = new Dictionary<string, DocAccessSummary>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, DocUserAccessSummary> _userViews = new Dictionary<string, DocUserAccessSummary>(StringComparer.OrdinalIgnoreCase);
        private readonly DateTime _nowUtc;
        private readonly string _siteUrl;
        private readonly string _source;

        public DocAccessAggregator(DateTime nowUtc, string siteUrl, string source)
        {
            _nowUtc = nowUtc;
            _siteUrl = siteUrl ?? string.Empty;
            _source = source ?? string.Empty;
        }

        /// <summary>
        /// 带"历史累计状态"的构造：增量采集时先载入上次的汇总，再叠加本次新增事件。
        /// 这样每次推送的都是**累计值**，与中心侧"取较大值"的合并策略一致（不会因增量而丢计数）。
        /// </summary>
        public DocAccessAggregator(DateTime nowUtc, string siteUrl, string source,
            IEnumerable<DocAccessSummary>? seed) : this(nowUtc, siteUrl, source)
        {
            if (seed == null) return;
            foreach (var s in seed)
            {
                if (s == null || string.IsNullOrWhiteSpace(s.DocUrlNorm)) continue;
                _documents[s.DocUrlNorm] = s;
                var sources = s.Sources;
                if (string.IsNullOrWhiteSpace(sources)) s.Sources = _source;
                else if (sources!.IndexOf(_source, StringComparison.OrdinalIgnoreCase) < 0) s.Sources = sources + "," + _source;
                s.UpdatedAt = _nowUtc;
            }
        }

        public int Accepted { get; private set; }
        public int SkippedNoise { get; private set; }
        /// <summary>装载"历史累计"的用户级访问热度（与文档级同样的种子语义：推累计值、中心取较大值）。</summary>
        public void SeedUserAccess(IEnumerable<DocUserAccessSummary>? seed)
        {
            if (seed == null) return;
            foreach (var r in seed)
            {
                if (r == null || string.IsNullOrWhiteSpace(r.UserLogin) || string.IsNullOrWhiteSpace(r.DocUrlNorm)) continue;
                var key = r.UserLogin + "|" + r.DocUrlNorm + "|" + r.AccessDate.ToString("yyyyMMdd");
                _userViews[key] = r;
            }
        }
        public int SkippedNotDocument { get; private set; }
        /// <summary>不属于本站点（IIS 日志覆盖整个 Web 应用）而被跳过的请求数。</summary>
        public int SkippedOtherSite { get; private set; }

        public void Add(IisAccessEvent ev)
        {
            if (ev == null) return;
            if (string.IsNullOrWhiteSpace(ev.UserName) || IsAutomation(ev.UserAgent) || !ev.IsSuccessful)
            {
                SkippedNoise++;
                return;
            }

            // IIS 日志是**整个 Web 应用**的（实测同一份日志混着多个站点与站点相对路径），
            // 因此只接受"明确属于本站点前缀"的路径——否则 /prattweb 这类其他站点路径会被错误归到本站点。
            var url = AccessUrlNormalizer.Normalize(ev.UriStem);
            var sitePath = AccessUrlNormalizer.SitePath(_siteUrl);
            var belongsToSite = url.Length > 0 &&
                (sitePath.Length <= 1 || string.Equals(url, sitePath, StringComparison.Ordinal) ||
                 url.StartsWith(sitePath + "/", StringComparison.Ordinal));
            if (!belongsToSite)
            {
                SkippedOtherSite++;
                return;
            }

            if (SharePointSystemPathFilter.IsSystemPath(url) || IsStatic(url) || !LooksLikeDocument(url))
            {
                SkippedNotDocument++;
                return;
            }

            if (!_documents.TryGetValue(url, out var sum))
            {
                sum = new DocAccessSummary
                {
                    SiteUrl = _siteUrl, DocUrlNorm = url, Sources = _source, UpdatedAt = _nowUtc
                };
                _documents[url] = sum;
            }

            if (sum.LastAccessUtc == null || ev.OccurredUtc > sum.LastAccessUtc) sum.LastAccessUtc = ev.OccurredUtc;
            if (ev.IsWrite)
            {
                if (sum.LastWriteUtc == null || ev.OccurredUtc > sum.LastWriteUtc) sum.LastWriteUtc = ev.OccurredUtc;
            }
            else
            {
                if (sum.LastViewUtc == null || ev.OccurredUtc > sum.LastViewUtc) sum.LastViewUtc = ev.OccurredUtc;
            }

            var age = (_nowUtc - ev.OccurredUtc).TotalDays;
            if (age <= 30) sum.AccessCount30d++;
            if (age <= 180) sum.AccessCount180d++;
            if (age <= 365) sum.AccessCount365d++;

            // 用户级访问热度（只算"读"，写事件不算查看）：供 sp_view_access / "访问热度·活跃用户"用。
            // IIS 日志里的 cs-username 形如 i:0#.w|CONTOSO\svc-monitoring，取最后一段。
            if (!ev.IsWrite)
            {
                var user = NormalizeUser(ev.UserName);
                if (user.Length > 0)
                {
                    var date = ev.OccurredUtc.Date;
                    var key = user + "|" + url + "|" + date.ToString("yyyyMMdd");
                    if (!_userViews.TryGetValue(key, out var uv))
                    {
                        uv = new DocUserAccessSummary
                        {
                            SiteUrl = _siteUrl, UserLogin = user, DocUrlNorm = url, AccessDate = date,
                            FirstAtUtc = ev.OccurredUtc, LastAtUtc = ev.OccurredUtc, Sources = _source
                        };
                        _userViews[key] = uv;
                    }
                    uv.AccessCount++;
                    if (ev.OccurredUtc < uv.FirstAtUtc) uv.FirstAtUtc = ev.OccurredUtc;
                    if (ev.OccurredUtc > uv.LastAtUtc) uv.LastAtUtc = ev.OccurredUtc;
                }
            }

            Accepted++;
        }

        public IReadOnlyCollection<DocAccessSummary> Build() => _documents.Values;

        /// <summary>用户级访问热度（按 用户+文档+天 聚合）。</summary>
        public IReadOnlyCollection<DocUserAccessSummary> BuildUserAccess() => _userViews.Values;

        /// <summary>去掉声明前缀：i:0#.w|CONTOSO\svc-monitoring → CONTOSO\svc-monitoring。</summary>
        private static string NormalizeUser(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
            var s = raw!.Trim();
            if (s == "-") return string.Empty;
            var bar = s.LastIndexOf('|');
            if (bar >= 0 && bar < s.Length - 1) s = s.Substring(bar + 1);
            return s.Trim();
        }

        private static bool IsAutomation(string? userAgent)
        {
            if (string.IsNullOrWhiteSpace(userAgent)) return false;
            var ua = userAgent!;
            foreach (var m in AutomationMarkers)
                if (ua.IndexOf(m, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }

        private static bool IsStatic(string url)
        {
            var dot = url.LastIndexOf('.');
            if (dot < 0 || dot == url.Length - 1) return false;
            return StaticExtensions.Contains(url.Substring(dot));
        }

        /// <summary>必须是"有扩展名的文件路径"，排除站点根与 API 端点（如 /sites/x/prattapi/menu/all）。</summary>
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
