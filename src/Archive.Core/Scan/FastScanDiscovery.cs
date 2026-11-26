using System;

namespace Archive.Core.Scan
{
    /// <summary>
    /// FastScan 的"定位"SQL：不依赖 SOM，从配置库解析内容库，再从内容库拿到站点/根 Web。
    /// 链路（实测于 192.0.2.6）：
    ///   配置库 dbo.SiteMap.Path → DatabaseId → dbo.Objects.Name = 内容库名
    ///   内容库 dbo.Sites.FullUrl → Id(SiteId) + RootWebId + AuditFlags
    /// 全部只读；任何写入语句都不允许出现在这里。
    /// </summary>
    public static class FastScanDiscoverySql
    {
        /// <summary>配置库：站点路径 → 内容库名（同一 SQL 实例内）。</summary>
        public const string ConfigDbContentDatabase = @"SELECT TOP 1 o.[Name]
FROM dbo.SiteMap sm WITH(NOLOCK)
JOIN dbo.Objects o WITH(NOLOCK) ON o.[Id] = sm.[DatabaseId]
WHERE sm.[Path] = @SitePath AND sm.[DeleteTransactionId] = 0x
ORDER BY sm.[Version] DESC";

        /// <summary>
        /// 内容库：站点路径 → SiteId + 根 WebId + 审计开关。
        /// 实测（WSS_Content_IncSyncSim）：`dbo.Sites.FullUrl` 为空，站点 URL 实际落在根 Web 上（`Webs.ParentWebId IS NULL`），
        /// 因此这里按根 Web 定位；AuditFlags 取 `Sites`（可能为 NULL，表示站点未开启审计）。
        /// </summary>
        public const string ContentDbRootWeb = @"SELECT TOP 1 w.[SiteId], w.[Id] AS RootWebId, w.[FullUrl], s.[AuditFlags]
FROM dbo.Webs w WITH(NOLOCK)
LEFT JOIN dbo.Sites s WITH(NOLOCK) ON s.[Id] = w.[SiteId]
WHERE w.[ParentWebId] IS NULL AND w.[DeleteTransactionId] = 0x AND w.[FullUrl] = @Root";

        /// <summary>站点 URL → 配置库 SiteMap 用的路径（带前导斜杠、不带尾斜杠；实测不带斜杠查不到）。</summary>
        public static string SiteMapPath(string? siteUrl)
        {
            var path = FastScanPath.SitePath(siteUrl).Trim();
            if (path.Length == 0) return "/";
            path = path.TrimEnd('/');
            if (path.Length == 0) return "/";
            return path.StartsWith("/", StringComparison.Ordinal) ? path : "/" + path;
        }

        /// <summary>扫描根路径（AllDocs.DirName 前缀，无前导斜杠，如 sites/A）。</summary>
        public static string RootPath(string? siteUrl)
            => SiteMapPath(siteUrl).Trim('/');
    }
}
