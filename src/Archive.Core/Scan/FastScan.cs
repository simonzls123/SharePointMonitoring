using System;
using System.Collections.Generic;
using Archive.Core.Models;

namespace Archive.Core.Scan
{
    /// <summary>
    /// FastScan（内容库直读）取到的原始行（PRD v3 R4）。
    /// 对应 Mover 已验证的 AllDocs 查询列：DirName / LeafName / Type / Size / TimeLastModified / TimeCreated。
    /// </summary>
    public sealed class FastScanRow
    {
        public string? DirName { get; set; }
        public string? LeafName { get; set; }
        /// <summary>0=文件、1=文件夹、2=文档集。</summary>
        public int Type { get; set; }
        public long Length { get; set; }
        public DateTime? ModifiedUtc { get; set; }
        public DateTime? CreatedUtc { get; set; }
    }

    /// <summary>
    /// FastScan 的 SQL 文本（与 Mover 生产版一致）。放在核心库里，便于断言"过滤条件不被误改"。
    /// 说明：一次有序流式读取，不用 keyset 分页（分页游标会让索引 seek 失效）。
    /// </summary>
    public static class FastScanSql
    {
        public const int MaxLevel = 1;

        public const string Text = @"SELECT DirName, LeafName, Type, TimeLastModified, Size, Level, TimeCreated, DoclibRowId
FROM AllDocs a WITH(NOLOCK)
WHERE SiteId = @SiteId AND WebId = @WebId
  AND DeleteTransactionId = 0x
  AND Level = 1
  AND DirName >= @Root AND DirName < @RootNext
  AND DirName NOT LIKE '%/Forms'
  AND a.ListId IS NOT NULL
  AND NOT EXISTS (SELECT 1 FROM dbo.Lists l WITH(NOLOCK)
                  WHERE l.tp_ID = a.ListId AND (l.tp_Flags & 0x0000000000000100) <> 0)
  -- 系统路径前置过滤（实测：仅靠 Forms + 隐藏列表挡不住 _catalogs/_cts/_private/_vti_pvt）
  AND a.DirName NOT LIKE '%/[_]%'      -- 任意层级下以 _ 开头的系统目录
  AND a.DirName NOT LIKE '[_]%'
  AND a.DirName NOT LIKE '%/[F]orms'
  AND a.LeafName NOT LIKE '~$%'        -- Office 锁文件
  AND a.LeafName NOT LIKE '%[.]tmp'
ORDER BY DirName, LeafName, Level";

        /// <summary>计算前缀区间上界（"abc" → "abd"），用于 DirName 范围扫描。</summary>
        /// <summary>
        /// 追加"扫描分片"谓词，把同一个网站集的全量扫描切给 N 台 Agent（PRD v3 多机并行效率）。
        ///
        /// 分片键取 CHECKSUM(DirName, LeafName)：① 只依赖 SQL 自己算，不需要额外读列（配合
        /// SequentialAccess 也不会打乱列序）；② 对同一行稳定，重启/换机器重扫得到同一片，
        /// 不会出现"文件在两片间漂移"；③ 分布近似均匀（实测 6014 行站点两片 3011/3003）。
        ///
        /// 负数保护用 `(x % n + n) % n`：CHECKSUM 可能返回负值，直接 ABS 在 int.MinValue 上会溢出报错。
        /// shardCount &lt;= 1 时返回原 SQL（不改既有行为）。
        /// </summary>
        public static string WithShard(int shardCount, int shardIndex)
        {
            if (shardCount <= 1) return Text;
            var idx = ((shardIndex % shardCount) + shardCount) % shardCount;
            // 必须插在 ORDER BY **之前**（现场踩过：追加到末尾会变成 "ORDER BY … AND …"，SQL 直接语法报错，
            // 表现为每轮 FastScan "行=0 候选=0"，日志里只有一句 'AND' 附近有语法错误）。
            const string orderBy = "\nORDER BY DirName, LeafName, Level";
            var predicate = "\n  AND ((CHECKSUM(a.DirName, a.LeafName) % @ShardCount + @ShardCount) % @ShardCount) = @ShardIndex  -- 扫描分片 "
                + idx + "/" + shardCount;
            var at = Text.IndexOf(orderBy, StringComparison.Ordinal);
            return at < 0 ? Text + predicate : Text.Substring(0, at) + predicate + Text.Substring(at);
        }

        /// <summary>计算前缀区间上界（"abc" → "abd"），用于 DirName 范围扫描。</summary>
        public static string NextPrefix(string rootPath)
        {
            var s = (rootPath ?? string.Empty).TrimEnd('/');
            if (s.Length == 0) return "/";
            var chars = s.ToCharArray();
            for (var i = chars.Length - 1; i >= 0; i--)
            {
                if (chars[i] < char.MaxValue)
                {
                    chars[i]++;
                    return new string(chars, 0, i + 1);
                }
            }
            return s + "\uFFFF";
        }
    }

    /// <summary>
    /// 规范化文档 URL：把 AllDocs 的 (DirName, LeafName) 还原成 server-relative URL。
    /// 与中心侧、复核侧使用同一函数，保证幂等键与 archive_item.original_url 完全一致。
    /// </summary>
    public static class FastScanPath
    {
        public static string SitePath(string? siteUrl)
        {
            if (string.IsNullOrWhiteSpace(siteUrl)) return "/";
            var s = siteUrl!.Trim();
            if (Uri.TryCreate(s, UriKind.Absolute, out var u)) return u.AbsolutePath;
            return s.StartsWith("/", StringComparison.Ordinal) ? s : "/" + s;
        }

        public static string Compose(string? siteUrl, string? dirName, string? leafName)
        {
            var leaf = (leafName ?? string.Empty).Replace('\\', '/').Trim();
            if (leaf.Length == 0) return string.Empty;
            var slash = leaf.LastIndexOf('/');        // LeafName 应为纯文件名，防御性取最后一段
            if (slash >= 0) leaf = leaf.Substring(slash + 1);

            var site = SitePath(siteUrl).Trim('/');
            var dir = (dirName ?? string.Empty).Replace('\\', '/').Trim('/');

            string combined;
            if (dir.Length == 0) combined = site.Length == 0 ? leaf : site + "/" + leaf;
            else if (site.Length == 0) combined = dir + "/" + leaf;
            else if (dir.StartsWith(site, StringComparison.OrdinalIgnoreCase)) combined = dir + "/" + leaf;
            else combined = site + "/" + dir + "/" + leaf;
            return "/" + Collapse(combined).Trim('/');
        }

        private static string Collapse(string path)
        {
            var parts = path.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            return string.Join("/", parts);
        }
    }

    /// <summary>
    /// FastScan 命中判定：复用与 SOM 扫描完全相同的策略判定（含系统路径硬排除），
    /// 避免"两种扫描源两套规则"导致的漏排/误排。
    /// </summary>
    public static class FastScanMatcher
    {
        /// <summary>FastScan 行 → 文件元数据（仅文件类型；Type != 0 返回 null）。</summary>
        public static SharePointFileInfo? ToFileInfo(string siteUrl, Guid webId, FastScanRow row)
        {
            if (row == null || row.Type != 0) return null;
            var url = FastScanPath.Compose(siteUrl, row.DirName, row.LeafName);
            if (url.Length == 0) return null;
            var name = (row.LeafName ?? string.Empty).Replace('\\', '/');
            var slash = name.LastIndexOf('/');
            if (slash >= 0) name = name.Substring(slash + 1);
            return new SharePointFileInfo
            {
                SiteUrl = siteUrl ?? string.Empty,
                WebId = webId,
                ServerRelativeUrl = url,
                FileName = name,
                Length = row.Length,
                ModifiedUtc = row.ModifiedUtc ?? default,
                CreatedUtc = row.CreatedUtc ?? default
            };
        }

        /// <summary>命中返回原因文本，未命中返回 null（与 ArchiveCandidateScanner.Evaluate 同一实现）。</summary>
        public static string? Evaluate(SharePointFileInfo file, ArchivePolicySpec policy, DateTime nowUtc)
            => ArchiveCandidateScanner.Evaluate(file, policy, nowUtc);

        /// <summary>批量评估：把 FastScan 行过滤成候选（跳过文件夹、系统路径、不满足条件者）。</summary>
        public static IReadOnlyList<(FastScanRow Row, SharePointFileInfo File, string Reason)> Filter(
            string siteUrl, Guid webId, IEnumerable<FastScanRow> rows, ArchivePolicySpec policy, DateTime nowUtc)
        {
            var list = new List<(FastScanRow, SharePointFileInfo, string)>();
            if (rows == null) return list;
            foreach (var row in rows)
            {
                var file = ToFileInfo(siteUrl, webId, row);
                if (file == null) continue;
                var reason = Evaluate(file, policy, nowUtc);
                if (reason == null) continue;
                list.Add((row, file, reason));
            }
            return list;
        }
    }
}
