using System;
using System.Collections.Generic;
using System.Data.SqlClient;
using System.Threading;
using System.Threading.Tasks;
using Archive.Core.Scan;

namespace Archive.Agent
{
    /// <summary>
    /// 网站集目录树采集（2026-09-19 现场口径对齐）。
    /// 管理中心要能"打开 SP 中所有网站集的树结构，然后选一个目录"，而原来的"从扫描结果选文件夹"必须先扫过才有数据。
    /// 这里由 Agent 直接读库枚举（只读、archive_ro）：
    ///   配置库 SiteMap+Objects → 全部网站集；内容库 Webs → 根 Web；
    ///   内容库 AllDocs(DISTINCT DirName) → 目录；内容库 Lists(tp_ServerTemplate=101) → 文档库根（空库也能出现）。
    /// 按站点整片上报中心（POST api/archive/agent/tree）。
    /// 护栏：MaxSites 默认 200、MaxFoldersPerSite 默认 5000。
    /// </summary>
    public sealed class SiteTreeCollector
    {
        private readonly ArchiveAgentOptions _options;
        private readonly CenterClient _center;
        private readonly Action<string> _log;

        public SiteTreeCollector(ArchiveAgentOptions options, CenterClient center, Action<string>? log = null)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _center = center ?? throw new ArgumentNullException(nameof(center));
            _log = log ?? (_ => { });
        }

        public async Task<int> CollectOnceAsync(CancellationToken ct)
        {
            var opt = _options.SiteTree ?? new SiteTreeOptions();
            var maxSites = Math.Max(1, opt.MaxSites);
            var maxFolders = Math.Max(100, opt.MaxFoldersPerSite);
            var configConn = ResolveConfigDbConnectionString();
            var timeout = _options.FastScan?.CommandTimeoutSeconds ?? 600;
            var sites = ReadSiteCollections(configConn, maxSites, timeout);
            _log($"目录树采集：配置库解析到 {sites.Count} 个网站集（上限 {maxSites}）");

            var pushed = 0;
            foreach (var site in sites)
            {
                if (ct.IsCancellationRequested) break;
                try
                {
                    var folders = ReadFolders(configConn, site.SitePath, maxFolders, timeout);
                    if (folders == null) { _log("目录树采集：跳过 " + site.SitePath + "（内容库/根 Web 解析失败）"); continue; }
                    var ok = await _center.PushSiteTreeAsync(new SiteTreePush
                    {
                        AgentId = _options.AgentId,
                        SiteUrl = BuildAbsoluteSiteUrl(site.SitePath),
                        SitePath = site.SitePath,
                        Folders = folders
                    }, ct).ConfigureAwait(false);
                    if (ok) pushed++;
                }
                catch (Exception ex) { _log("目录树采集失败（" + site.SitePath + "）：" + ex.Message); }
            }
            _log($"目录树采集完成：成功上报 {pushed}/{sites.Count} 个网站集");
            return pushed;
        }

        private string ResolveConfigDbConnectionString()
        {
            if (!string.IsNullOrWhiteSpace(_options.FastScan?.ConfigDbConnectionString))
                return _options.FastScan!.ConfigDbConnectionString!;
            string? dsn = null;
            try
            {
                using (var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                    @"SOFTWARE\Microsoft\Shared Tools\Web Server Extensions\16.0\Secure\ConfigDB"))
                    dsn = k?.GetValue("dsn") as string;
            }
            catch { }
            if (string.IsNullOrWhiteSpace(dsn))
                throw new InvalidOperationException("目录树采集需要配置库连接串（FastScan.ConfigDbConnectionString 或农场 ConfigDB 注册表 dsn）");
            var b = new SqlConnectionStringBuilder(dsn) { ConnectTimeout = 15 };
            if (!string.IsNullOrWhiteSpace(_options.FastScan?.SqlUser))
            {
                b.IntegratedSecurity = false;
                b.UserID = _options.FastScan!.SqlUser!;
                b.Password = _options.FastScan.SqlPassword ?? string.Empty;
            }
            return b.ConnectionString;
        }

        private static List<SiteRow> ReadSiteCollections(string configConn, int maxSites, int timeout)
        {
            var list = new List<SiteRow>();
            using (var conn = new SqlConnection(configConn))
            {
                conn.Open();
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = Sql.SiteCollections;
                    cmd.CommandTimeout = timeout;
                    Add(cmd, "@Max", maxSites);
                    using (var rd = cmd.ExecuteReader())
                        while (rd.Read())
                        {
                            if (rd.IsDBNull(0)) continue;
                            var p = NormalizeSitePath(rd.GetString(0));
                            if (p.Length == 0) continue;   // 根站点集("/")不进归档目录树
                            list.Add(new SiteRow { SitePath = p });
                        }
                }
            }
            return list;
        }

        private List<SiteTreeFolder>? ReadFolders(string configConn, string sitePath, int maxFolders, int timeout)
        {
            var server = new SqlConnectionStringBuilder(configConn).DataSource;
            string? dbName;
            using (var conn = new SqlConnection(configConn))
            {
                conn.Open();
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = Sql.ContentDbName;
                    cmd.CommandTimeout = timeout;
                    Add(cmd, "@SitePath", sitePath);
                    dbName = cmd.ExecuteScalar() as string;
                }
            }
            if (string.IsNullOrWhiteSpace(dbName)) return null;

            var root = sitePath.Trim('/');
            var rootNext = FastScanSql.NextPrefix(root);
            using (var conn = new SqlConnection(BuildContentDbConnectionString(server, dbName!)))
            {
                conn.Open();
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = Sql.RootWeb;
                    cmd.CommandTimeout = timeout;
                    Add(cmd, "@Root", root);
                    using (var rd = cmd.ExecuteReader())
                        if (!rd.Read()) return null;
                }

                var found = new Dictionary<string, SiteTreeFolder>(StringComparer.OrdinalIgnoreCase);
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = Sql.FolderRows;
                    cmd.CommandTimeout = timeout;
                    Add(cmd, "@Root", root);
                    Add(cmd, "@RootNext", rootNext);
                    Add(cmd, "@Max", maxFolders);
                    using (var rd = cmd.ExecuteReader())
                        while (rd.Read())
                        {
                            if (rd.IsDBNull(0)) continue;
                            var dir = rd.GetString(0).Trim('/');
                            if (dir.Length == 0) continue;
                            var full = "/" + dir;
                            if (!found.ContainsKey(full))
                                found[full] = new SiteTreeFolder
                                {
                                    Path = full, Name = LastSegment(full),
                                    FileCount = rd.IsDBNull(1) ? 0 : Convert.ToInt32(rd.GetValue(1))
                                };
                        }
                }
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = Sql.LibraryRoots;
                    cmd.CommandTimeout = timeout;
                    Add(cmd, "@Root", root);
                    Add(cmd, "@RootNext", rootNext);
                    using (var rd = cmd.ExecuteReader())
                        while (rd.Read())
                        {
                            if (rd.IsDBNull(1)) continue;
                            var dir = rd.GetString(1).Trim('/');
                            if (dir.Length == 0) continue;
                            var full = "/" + dir;
                            if (!found.ContainsKey(full))
                                found[full] = new SiteTreeFolder { Path = full, Name = LastSegment(full), FileCount = 0 };
                        }
                }

                var all = new Dictionary<string, SiteTreeFolder>(StringComparer.OrdinalIgnoreCase);
                foreach (var f in found.Values)
                {
                    var parts = f.Path.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
                    var acc = string.Empty;
                    for (var i = 0; i < parts.Length; i++)
                    {
                        acc += "/" + parts[i];
                        if (!found.ContainsKey(acc) && !all.ContainsKey(acc))
                            all[acc] = new SiteTreeFolder { Path = acc, Name = parts[i], FileCount = 0 };
                    }
                    all[f.Path] = f;
                }
                var final = new List<SiteTreeFolder>();
                foreach (var f in all.Values)
                {
                    if (final.Count >= maxFolders) break;
                    final.Add(f);
                }
                return final;
            }
        }

        private string BuildAbsoluteSiteUrl(string sitePath)
        {
            var host = string.IsNullOrWhiteSpace(_options.SiteTree?.FarmsWebAppHost)
                ? FirstSiteUrlHost()
                : _options.SiteTree!.FarmsWebAppHost!.TrimEnd('/');
            return host + sitePath;
        }

        /// <summary>宿主名优先取配置；否则从 SiteUrls[0] 反推（形如 http://host/sites/A）。</summary>
        private string FirstSiteUrlHost()
        {
            var urls = _options.EffectiveSiteUrls();
            var first = (urls.Length > 0) ? urls[0] : null;
            if (!string.IsNullOrWhiteSpace(first) && Uri.TryCreate(first, UriKind.Absolute, out var u))
                return u.Scheme + "://" + u.Authority;
            return (_options.CenterBaseUrl ?? string.Empty).TrimEnd('/');
        }

        private string BuildContentDbConnectionString(string server, string dbName)
        {
            var b = new SqlConnectionStringBuilder
            { DataSource = server, InitialCatalog = dbName, ConnectTimeout = 15, MultipleActiveResultSets = false };
            if (string.IsNullOrWhiteSpace(_options.FastScan?.SqlUser)) b.IntegratedSecurity = true;
            else
            {
                b.IntegratedSecurity = false;
                b.UserID = _options.FastScan!.SqlUser!;
                b.Password = _options.FastScan.SqlPassword ?? string.Empty;
            }
            return b.ConnectionString;
        }

        private static string NormalizeSitePath(string path)
        {
            var p = path.Trim().Replace('\\', '/');
            if (!p.StartsWith("/", StringComparison.Ordinal)) p = "/" + p;
            p = p.Length > 1 ? p.TrimEnd('/') : p;
            return p == "/" ? string.Empty : p;
        }

        private static string LastSegment(string path)
        {
            var i = path.LastIndexOf('/');
            return i >= 0 && i < path.Length - 1 ? path.Substring(i + 1) : path;
        }

        private static void Add(SqlCommand cmd, string name, object value)
        {
            var p = cmd.CreateParameter();
            p.ParameterName = name;
            p.Value = value ?? DBNull.Value;
            cmd.Parameters.Add(p);
        }

        private sealed class SiteRow { public string SitePath = string.Empty; }

        private static class Sql
        {
            public const string SiteCollections = @"SELECT TOP (@Max) sm.[Path]
FROM dbo.SiteMap sm WITH(NOLOCK)
WHERE sm.[DeleteTransactionId] = 0x AND sm.[Path] IS NOT NULL AND sm.[Path] <> N'/'
GROUP BY sm.[Path]
ORDER BY sm.[Path]";

            public const string ContentDbName = @"SELECT TOP 1 o.[Name]
FROM dbo.SiteMap sm WITH(NOLOCK) JOIN dbo.Objects o WITH(NOLOCK) ON o.[Id] = sm.[DatabaseId]
WHERE sm.[Path] = @SitePath AND sm.[DeleteTransactionId] = 0x ORDER BY sm.[Version] DESC";

            public const string RootWeb = @"SELECT TOP 1 w.[SiteId], w.[Id]
FROM dbo.Webs w WITH(NOLOCK)
WHERE w.[ParentWebId] IS NULL AND w.[DeleteTransactionId] = 0x AND w.[FullUrl] = @Root";

            public const string FolderRows = @"SELECT TOP (@Max) a.[DirName], COUNT_BIG(*) AS Files
FROM AllDocs a WITH(NOLOCK)
WHERE a.[DeleteTransactionId] = 0x AND a.[Level] = 1 AND a.[Type] = 0
  AND a.[DirName] >= @Root AND a.[DirName] < @RootNext
  AND a.[ListId] IS NOT NULL
  AND a.[DirName] NOT LIKE '%/Forms'
  AND a.[DirName] NOT LIKE '%/[_]%' AND a.[DirName] NOT LIKE '[_]%'
  AND a.[LeafName] NOT LIKE '~$%' AND a.[LeafName] NOT LIKE '%[.]tmp'
GROUP BY a.[DirName] ORDER BY a.[DirName]";

            public const string LibraryRoots = @"SELECT l.[tp_ID], MIN(a.[DirName]) AS RootDir
FROM dbo.Lists l WITH(NOLOCK)
JOIN dbo.Webs w WITH(NOLOCK) ON w.[Id] = l.[tp_WebId]
LEFT JOIN AllDocs a WITH(NOLOCK) ON a.[ListId] = l.[tp_ID] AND a.[DeleteTransactionId] = 0x AND a.[Level] = 1
WHERE l.[tp_ServerTemplate] = 101 AND l.[tp_DeleteTransactionId] = 0x
  AND w.[DeleteTransactionId] = 0x AND w.[FullUrl] >= @Root AND w.[FullUrl] < @RootNext
GROUP BY l.[tp_ID]";
        }
    }

    /// <summary>目录树采集配置（默认关闭；开启后按 IntervalSeconds 周期采集）。</summary>
    public sealed class SiteTreeOptions
    {
        public bool Enabled { get; set; } = false;
        public int IntervalSeconds { get; set; } = 21600;
        public int MaxSites { get; set; } = 200;
        public int MaxFoldersPerSite { get; set; } = 5000;
        public string? FarmsWebAppHost { get; set; }
    }

    /// <summary>中心上报载荷（对应 ApiContracts.SiteTreePushRequest）。</summary>
    public sealed class SiteTreePush
    {
        public string AgentId { get; set; } = string.Empty;
        public string SiteUrl { get; set; } = string.Empty;
        public string? SitePath { get; set; }
        public List<SiteTreeFolder> Folders { get; set; } = new List<SiteTreeFolder>();
    }

    public sealed class SiteTreeFolder
    {
        public string Path { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public int FileCount { get; set; }
    }
}
