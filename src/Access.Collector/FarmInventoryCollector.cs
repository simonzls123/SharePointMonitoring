using System;
using System.Collections.Generic;

namespace Access.Collector
{
    /// <summary>盘点结果（直接序列化成中心 /api/agents/inventory 的请求体）。</summary>
    public sealed class FarmInventoryPayload
    {
        public string AgentId { get; set; } = string.Empty;
        public string MachineName { get; set; } = string.Empty;
        public string FarmId { get; set; } = string.Empty;
        public DateTime CollectedAtUtc { get; set; }
        public List<InventoryWebApplication> WebApplications { get; set; } = new List<InventoryWebApplication>();
        public List<InventorySiteCollection> SiteCollections { get; set; } = new List<InventorySiteCollection>();
    }

    public sealed class InventoryWebApplication
    {
        public string Url { get; set; } = string.Empty;
        public string? Name { get; set; }
        public string? AppPool { get; set; }
        public List<InventoryContentDatabase> ContentDatabases { get; set; } = new List<InventoryContentDatabase>();
    }

    public sealed class InventoryContentDatabase
    {
        public string Name { get; set; } = string.Empty;
        public string? SqlServer { get; set; }
        public int? SiteCount { get; set; }
        public long? SizeBytes { get; set; }
        public string? Status { get; set; }
    }

    public sealed class InventorySiteCollection
    {
        public string Url { get; set; } = string.Empty;
        public string? Owner { get; set; }
        public string? SecondaryOwner { get; set; }
        public string? LockState { get; set; }
        public string? ContentDatabaseName { get; set; }
        public string? WebApplicationUrl { get; set; }
        public long? StorageBytes { get; set; }
        public long? DocumentCount { get; set; }
        public int? LibraryCount { get; set; }
        public int? ListCount { get; set; }
        public int? WebCount { get; set; }
        /// <summary>站点集 GUID（SPSite.ID）——用户级访问热度上报 sp_view_access.SiteId 需要它。</summary>
        public Guid? SiteId { get; set; }
    }

    /// <summary>
    /// 农场盘点采集（SOM）：容量风险的数据生产者（2026-09-22 补齐）。
    ///
    /// 之前中心库里 `web_application` / `content_database` / `site_collection` / `site_daily_snapshot`
    /// **只有 DbSeeder 写种子**（sp.contoso.local + 5-31 的假用量），容量风险页、容量预警（rule 51/52）、
    /// 站点风险评分的容量维度全是假数据。这里用 SharePoint Server Object Model 取真实值：
    ///   · Web 应用（Url / 名称 / 应用池）
    ///   · 内容库（库名 / SQL 实例 / 站点数 / 磁盘占用）
    ///   · 网站集（Url / 所有者 / 只读状态 / 所属内容库 / **存储用量 SPSite.Usage.Storage**）
    ///
    /// 说明：只读操作，不修改任何 SharePoint 对象；SOM 不可用时（非 SOM 构建）返回空并记录原因。
    /// 文档数/列表数为可选（取不到就报 0，中心按 0 落库，不编造）。
    /// </summary>
    public static class FarmInventoryCollector
    {
        public static FarmInventoryPayload Collect(CollectorOptions options, Action<string> log,
            string[]? webApplicationFilter = null, string[]? siteFilter = null)
        {
            var payload = new FarmInventoryPayload
            {
                AgentId = options.CollectorId,
                MachineName = Environment.MachineName,
                CollectedAtUtc = DateTime.UtcNow
            };

#if SHAREPOINT_SOM
            try
            {
                var farm = Microsoft.SharePoint.Administration.SPFarm.Local;
                if (farm == null) { log("盘点：SPFarm.Local 为空（本机不是 SharePoint 服务器？）"); return payload; }
                payload.FarmId = farm.Id.ToString();

                // SPWebService 在农场里可能按服务器各有一份实例 → 用 URL 去重，避免重复上报
                var seenWebApps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (Microsoft.SharePoint.Administration.SPService service in farm.Services)
                {
                    var ws = service as Microsoft.SharePoint.Administration.SPWebService;
                    if (ws == null) continue;

                    foreach (Microsoft.SharePoint.Administration.SPWebApplication wa in ws.WebApplications)
                    {
                        var waUrl = DefaultUrl(wa);
                        if (string.IsNullOrEmpty(waUrl)) continue;
                        if (!seenWebApps.Add(waUrl)) continue;
                        if (!Matches(waUrl, webApplicationFilter)) continue;

                        var waDto = new InventoryWebApplication
                        {
                            Url = waUrl,
                            Name = Safe(() => wa.Name),
                            AppPool = Safe(() => wa.ApplicationPool == null ? null : wa.ApplicationPool.Name)
                        };

                        foreach (Microsoft.SharePoint.Administration.SPContentDatabase cdb in wa.ContentDatabases)
                        {
                            try
                            {
                                waDto.ContentDatabases.Add(new InventoryContentDatabase
                                {
                                    Name = cdb.Name,
                                    SqlServer = Safe(() => cdb.NormalizedDataSource),
                                    SiteCount = SafeInt(() => (int)cdb.CurrentSiteCount),
                                    SizeBytes = SafeLong(() => (long)cdb.DiskSizeRequired),
                                    Status = Safe(() => cdb.Status.ToString())
                                });
                            }
                            catch (Exception ex) { log("盘点：内容库读取失败 " + cdb.Name + "：" + ex.Message); }
                        }
                        payload.WebApplications.Add(waDto);

                        // SPSiteCollection 是非泛型集合 → 显式声明元素类型，避免拿到 object
                        foreach (Microsoft.SharePoint.SPSite site in wa.Sites)
                        {
                            try
                            {
                                var siteUrl = site.Url == null ? string.Empty : site.Url.TrimEnd('/');
                                if (siteUrl.Length == 0) continue;
                                if (!Matches(siteUrl, siteFilter)) continue;

                                var dto = new InventorySiteCollection
                                {
                                    Url = siteUrl,
                                    Owner = Safe(() => site.Owner == null ? null : site.Owner.LoginName),
                                    SecondaryOwner = Safe(() => site.SecondaryContact == null ? null : site.SecondaryContact.LoginName),
                                    ContentDatabaseName = Safe(() => site.ContentDatabase == null ? null : site.ContentDatabase.Name),
                                    WebApplicationUrl = waUrl,
                                    SiteId = SafeGuid(() => site.ID)
                                };
                                try { dto.StorageBytes = site.Usage.Storage; } catch { }
                                payload.SiteCollections.Add(dto);
                            }
                            catch (Exception ex) { log("盘点：网站集读取失败：" + ex.Message); }
                        }
                        log(string.Format("盘点：Web 应用 {0} 内容库 {1} 个，网站集累计 {2} 个",
                            waUrl, waDto.ContentDatabases.Count, payload.SiteCollections.Count));
                    }
                }
            }
            catch (Exception ex)
            {
                log("盘点失败：" + ex.Message);
            }
#else
            log("盘点源未编译（当前为非 SOM 构建，需要 -p:EnableSharePointSom=true）：跳过农场盘点");
#endif
            return payload;
        }

        private static bool Matches(string url, string[]? filter)
        {
            if (filter == null || filter.Length == 0) return true;
            foreach (var f in filter)
            {
                if (string.IsNullOrWhiteSpace(f)) continue;
                if (url.StartsWith(f.Trim().TrimEnd('/'), StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        private static string? Safe(Func<string?> get)
        {
            try { var v = get(); return string.IsNullOrWhiteSpace(v) ? null : v.Trim(); } catch { return null; }
        }

#if SHAREPOINT_SOM
        /// <summary>默认区域的访问 URL（SPWebApplication 本身没有 Url 属性）。</summary>
        private static string DefaultUrl(Microsoft.SharePoint.Administration.SPWebApplication wa)
        {
            try
            {
                // 注意：这台农场的 SPAlternateUrlCollection 索引器是 int 重载（传 SPUrlZone 编译不过），
                // 因此按 UrlZone 显式挑默认区域那条。
                foreach (Microsoft.SharePoint.Administration.SPAlternateUrl alt in wa.AlternateUrls)
                {
                    if (alt.UrlZone != Microsoft.SharePoint.Administration.SPUrlZone.Default) continue;
                    if (!string.IsNullOrWhiteSpace(alt.IncomingUrl)) return alt.IncomingUrl.TrimEnd('/');
                }
            }
            catch { }
            return string.Empty;
        }
#endif

        private static int? SafeInt(Func<int> get)
        {
            try { return get(); } catch { return null; }
        }

        private static long? SafeLong(Func<long> get)
        {
            try { return get(); } catch { return null; }
        }

        private static Guid? SafeGuid(Func<Guid> get)
        {
            try { var g = get(); return g == Guid.Empty ? (Guid?)null : g; } catch { return null; }
        }
    }
}
