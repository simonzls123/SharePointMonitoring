using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Archive.Core.Abstractions;
using Archive.Core.Models;

namespace Archive.Agent
{
    /// <summary>
    /// SharePoint 审计日志采集器（设计文档审计采集）。
    /// 按 Site Collection 维护时间水位游标，增量读 SPAuditQuery 区间，映射为上报载荷，经中心通用 ingest 去重入库。
    /// 用"晚到安全回看"避免边界丢事件；DedupKey 保证时间窗重叠/重试不产生重复。
    /// </summary>
    public sealed class AuditLogCollector
    {
        private readonly ISharePointGateway _gateway;
        private readonly CenterClient _center;
        private readonly ArchiveAgentOptions _options;
        private readonly Action<string> _log;
        private static readonly JsonSerializerOptions JsonOpts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };

        public AuditLogCollector(ISharePointGateway gateway, CenterClient center, ArchiveAgentOptions options, Action<string>? log = null)
        {
            _gateway = gateway;
            _center = center;
            _options = options;
            _log = log ?? (_ => { });
        }

        /// <summary>
        /// 采集一轮：遍历配置站点，拉取增量审计 → 分流上报 → 推进游标。返回上报条数。
        /// 审计分级：写/删/权限等关键事件逐条全量（带回看 + DedupKey 去重保证不丢不重）；
        /// View(读) 按 (用户,文档,天) 聚合计数（不回看以避免重复累加，接受少量晚到 View 的统计性误差）。
        /// </summary>
        public async Task<int> CollectOnceAsync(DateTime nowUtc, CancellationToken ct)
        {
            if (!_options.EnableAuditCollection || _options.AuditSiteUrls == null || _options.AuditSiteUrls.Length == 0)
                return 0;

            var cursors = LoadCursors();
            var total = 0;

            foreach (var site in _options.AuditSiteUrls)
            {
                if (ct.IsCancellationRequested) break;
                if (string.IsNullOrWhiteSpace(site)) continue;

                var last = cursors.TryGetValue(site, out var c) ? c : nowUtc.AddDays(-1);
                var since = last.AddMinutes(-Math.Max(0, _options.AuditLookbackMinutes)); // 写事件晚到回看
                var until = nowUtc;
                if (since >= until) continue;

                IReadOnlyList<SharePointAuditEntry> entries;
                try
                {
                    entries = await _gateway.QueryAuditEntriesAsync(site, since, until, _options.AuditMaxRowsPerSite, ct).ConfigureAwait(false);
                }
                catch (Exception ex) { _log($"审计采集 {site} 失败：{ex.Message}"); continue; }

                if (entries.Count == 0) { cursors[site] = until; continue; }

                var items = new List<object>();

                // 写/删/权限等关键事件：逐条全量（回看窗口内的重复由中心 DedupKey 去重）
                foreach (var e in entries.Where(e => !IsView(e.EventType)))
                    items.Add(new { type = "sp_audit", payload = ToAuditPayload(e) });

                // View(读)：仅计本游标之后(last)的，避免回看重叠重复累加；按 (用户,文档,天) 聚合增量
                var views = entries.Where(e => IsView(e.EventType) && e.OccurredUtc >= last)
                    .GroupBy(e => new { e.SiteId, e.UserLogin, e.DocLocation, Date = e.OccurredUtc.Date });
                foreach (var g in views)
                    items.Add(new { type = "sp_view_access", payload = ToViewPayload(g.Key.SiteId, g.Key.UserLogin, g.Key.DocLocation, g.Key.Date,
                        g.Count(), g.Min(x => x.OccurredUtc), g.Max(x => x.OccurredUtc), g.Select(x => x.ItemId).FirstOrDefault()) });

                if (items.Count == 0) { cursors[site] = until; continue; }

                    // 中心契约 IngestBatchRequest.BatchId 上限 64 字符（超出会被模型校验 400 拒绝）。
                    // 旧写法 "AgentId-audit-yyyyMMddHHmmssfff-guid32" 在 AgentId=DP-AGENT-1 时就有 67 字符，
                    // 导致审计上报**每批都被 400 拒**、审计数据一条都进不了库（现场实测）。
                    // 现在压缩时间戳（去掉毫秒）并截断 AgentId，最长 12+1+1+14+1+32 = 61。
                    var shortAgentId = _options.AgentId.Length <= 12 ? _options.AgentId : _options.AgentId.Substring(0, 12);
                    var batchId = $"{shortAgentId}-a{nowUtc:yyyyMMddHHmmss}-{Guid.NewGuid():N}";
                var ok = await _center.UploadIngestAsync(batchId, items.ToArray(), ct).ConfigureAwait(false);
                if (ok)
                {
                    cursors[site] = until; // View 计数阈值用 last，故游标直接推进到 until 不重复
                    total += items.Count;
                    _log($"审计采集 {site}：写事件 + View 聚合共 {items.Count} 项");
                }
                // 上报失败：不推进游标，下轮重试
            }

            SaveCursors(cursors);
            return total;
        }

        private static bool IsView(string? eventType) => string.Equals(eventType, "View", StringComparison.OrdinalIgnoreCase);

        private object ToAuditPayload(SharePointAuditEntry e) => new
        {
            farmId = _options.FarmId,
            siteId = e.SiteId,
            webId = e.WebId,
            listId = e.ListId,
            itemId = e.ItemId,
            itemType = e.ItemType,
            eventType = e.EventType,
            actionCategory = AuditCategory.Of(e.EventType),
            userLogin = e.UserLogin,
            docLocation = e.DocLocation,
            occurredUtc = e.OccurredUtc,
            eventDataXml = e.EventData,
            dedupKey = DedupKey(e)
        };

        private object ToViewPayload(Guid siteId, string? user, string? doc, DateTime date, int count, DateTime firstAt, DateTime lastAt, int? itemId) => new
        {
            farmId = _options.FarmId,
            siteId,
            userLogin = user,
            docLocation = doc,
            itemId,
            accessDate = date,
            accessCount = count,
            firstAtUtc = firstAt,
            lastAtUtc = lastAt
        };

        private static string DedupKey(SharePointAuditEntry e)
        {
            var raw = $"{e.SiteId}|{e.ItemId}|{e.OccurredUtc:O}|{e.EventType}|{e.UserLogin}|{e.DocLocation}";
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(raw))).Replace("-", "").ToLowerInvariant();
        }

        private Dictionary<string, DateTime> LoadCursors()
        {
            try
            {
                if (File.Exists(_options.AuditCursorFile))
                {
                    var json = File.ReadAllText(_options.AuditCursorFile);
                    var d = JsonSerializer.Deserialize<Dictionary<string, DateTime>>(json, JsonOpts);
                    if (d != null) return d;
                }
            }
            catch (Exception ex) { _log($"读取审计游标失败：{ex.Message}"); }
            return new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        }

        private void SaveCursors(Dictionary<string, DateTime> cursors)
        {
            try
            {
                var dir = Path.GetDirectoryName(_options.AuditCursorFile);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                // 原子写：先写临时文件再替换，避免崩溃留下半截 JSON
                var tmp = _options.AuditCursorFile + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(cursors));
                if (File.Exists(_options.AuditCursorFile)) File.Delete(_options.AuditCursorFile);
                File.Move(tmp, _options.AuditCursorFile);
            }
            catch (Exception ex) { _log($"保存审计游标失败：{ex.Message}"); }
        }
    }
}
