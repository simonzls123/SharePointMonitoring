using System;
using System.Collections.Generic;
using Archive.Core.Access;

namespace Access.Collector
{
    /// <summary>
    /// SharePoint 审计源（PRD v3 R3，SPAudit）。真实实现走 Server Object Model（需要站点集已开启审计）；
    /// 未启用 SHAREPOINT_SOM 构建（开发/CI）时返回空并记录原因——绝不用 IIS 数据冒充审计数据。
    /// </summary>
    public static class AuditAccessSource
    {
        public static IReadOnlyList<AuditAccessEntry> Read(string siteUrl, DateTime sinceUtc, DateTime untilUtc,
            int maxRows, Action<string> log)
        {
#if SHAREPOINT_SOM
            var result = new List<AuditAccessEntry>();
            using (var site = new Microsoft.SharePoint.SPSite(siteUrl))
            {
                var query = new Microsoft.SharePoint.SPAuditQuery(site);
                query.SetRangeStart(sinceUtc.ToLocalTime());     // SPAuditQuery 使用本地时间区间
                query.SetRangeEnd(untilUtc.ToLocalTime());
                var entries = site.Audit.GetEntries(query);
                var rootWeb = site.RootWeb;
                var count = 0;
                foreach (Microsoft.SharePoint.SPAuditEntry e in entries)
                {
                    if (count++ >= maxRows) break;
                    string? login = null;
                    try { login = rootWeb.AllUsers.GetByID(e.UserId)?.LoginName; } catch { }
                    var bar = login?.LastIndexOf('|') ?? -1;
                    if (bar >= 0 && bar < login!.Length - 1) login = login.Substring(bar + 1);   // 去声明前缀
                    result.Add(new AuditAccessEntry
                    {
                        SiteUrl = siteUrl,
                        DocLocation = e.DocLocation,
                        EventType = e.Event.ToString(),
                        UserLogin = login,
                        // SPAuditEntry.Occurred 已是 UTC（Kind=Unspecified）——
                        // 直接 ToUniversalTime() 会按本地时区再减一次偏移（现场实测早 8 小时），
                        // 详见 Archive.Core.Access.SharePointAuditTime。
                        OccurredUtc = SharePointAuditTime.ToUtc(e.Occurred),
                        ItemId = null
                    });
                }
            }
            return result;
#else
            log($"审计源未编译（当前为非 SOM 构建）：跳过 {siteUrl}");
            return Array.Empty<AuditAccessEntry>();
#endif
        }
    }
}
