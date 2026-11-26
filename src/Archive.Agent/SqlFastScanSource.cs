using System;
using System.Collections.Generic;
using System.Data.SqlClient;
using Archive.Core.Scan;
using Microsoft.Win32;

namespace Archive.Agent
{
    /// <summary>
    /// FastScan 数据源（PRD v3 R4/R5）：不依赖 SOM——
    /// 配置库（dbo.SiteMap + dbo.Objects）解析内容库名 → 内容库（dbo.Sites）取 SiteId/RootWebId/AuditFlags → AllDocs 有序流式读取。
    /// 只读：只发 SELECT，且默认使用 READ UNCOMMITTED 会话隔离（等价于查询级 NOLOCK），不写、不加长事务。
    /// </summary>
    public sealed class SqlFastScanSource : IFastScanSource
    {
        private readonly FastScanOptions _options;
        private readonly Action<string> _log;

        public SqlFastScanSource(FastScanOptions options, Action<string>? log = null)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _log = log ?? (_ => { });
        }

        public System.Threading.Tasks.Task<FastScanScope?> ResolveScopeAsync(string siteUrl, System.Threading.CancellationToken ct = default)
        {
            var configConn = ResolveConfigDbConnectionString();
            var server = new SqlConnectionStringBuilder(configConn).DataSource;
            string? dbName;
            using (var conn = new SqlConnection(configConn))
            {
                conn.Open();
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = FastScanDiscoverySql.ConfigDbContentDatabase;
                    cmd.CommandTimeout = _options.CommandTimeoutSeconds;
                    AddParam(cmd, "@SitePath", FastScanDiscoverySql.SiteMapPath(siteUrl));
                    dbName = cmd.ExecuteScalar() as string;
                }
            }
            if (string.IsNullOrWhiteSpace(dbName))
            {
                _log($"FastScan：配置库未找到站点 {siteUrl} 的内容库（SiteMap.Path={FastScanDiscoverySql.SiteMapPath(siteUrl)}）");
                return System.Threading.Tasks.Task.FromResult<FastScanScope?>(null);
            }

            var contentConn = BuildContentDbConnectionString(server, dbName!);
            using (var conn = new SqlConnection(contentConn))
            {
                conn.Open();
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = FastScanDiscoverySql.ContentDbRootWeb;
                    cmd.CommandTimeout = _options.CommandTimeoutSeconds;
                    AddParam(cmd, "@Root", FastScanDiscoverySql.RootPath(siteUrl));
                    using (var reader = cmd.ExecuteReader())
                    {
                        if (!reader.Read())
                        {
                            _log($"FastScan：内容库 {dbName} 未找到站点 {siteUrl}");
                            return System.Threading.Tasks.Task.FromResult<FastScanScope?>(null);
                        }
                        return System.Threading.Tasks.Task.FromResult<FastScanScope?>(new FastScanScope
                        {
                            SiteUrl = siteUrl,
                            SiteId = reader.GetGuid(0),
                            RootWebId = reader.GetGuid(1),
                            RootPath = FastScanDiscoverySql.RootPath(siteUrl),
                            AuditFlags = reader.IsDBNull(3) ? 0 : Convert.ToInt64(reader.GetValue(3))
                        });
                    }
                }
            }
        }

        /// <summary>流式读取：逐行回调，不在内存中累积（单站点可达数十万行，见 PRD v3 §6 生产规模）。</summary>
        public System.Threading.Tasks.Task ReadRowsAsync(FastScanScope scope, System.Func<FastScanRow, System.Threading.CancellationToken, System.Threading.Tasks.Task> onRow, System.Threading.CancellationToken ct = default)
        {
            if (scope == null) throw new ArgumentNullException(nameof(scope));
            if (onRow == null) throw new ArgumentNullException(nameof(onRow));
            var configConn = ResolveConfigDbConnectionString();
            var server = new SqlConnectionStringBuilder(configConn).DataSource;
            var dbName = ResolveContentDbName(configConn, scope.SiteUrl);
            if (string.IsNullOrWhiteSpace(dbName))
                return System.Threading.Tasks.Task.CompletedTask;

            using (var conn = new SqlConnection(BuildContentDbConnectionString(server, dbName!)))
            {
                conn.Open();
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = FastScanSql.WithShard(_options.ShardCount, _options.ShardIndex);
                    cmd.CommandTimeout = _options.CommandTimeoutSeconds;
                    AddParam(cmd, "@SiteId", scope.SiteId);
                    AddParam(cmd, "@WebId", scope.RootWebId);
                    AddParam(cmd, "@Root", scope.RootPath);
                    AddParam(cmd, "@RootNext", FastScanSql.NextPrefix(scope.RootPath));
                    if (_options.ShardCount > 1)
                    {
                        AddParam(cmd, "@ShardCount", _options.ShardCount);
                        AddParam(cmd, "@ShardIndex", _options.ShardIndex);
                    }
                    using (var reader = cmd.ExecuteReader(System.Data.CommandBehavior.SequentialAccess))
                    {
                        while (reader.Read())
                        {
                            if (ct.IsCancellationRequested) break;
                            var row = new FastScanRow
                            {
                                // SequentialAccess 下必须**按列序递增**读取（不能回头读靠前的列）：
                                // 现场实测（2026-09-19）原先先读 4 再读 3，直接抛
                                // “通过 CommandBehavior.SequentialAccess 只能读取序号 4 ...” → FastScan 永远 0 行。
                                DirName = reader.IsDBNull(0) ? null : reader.GetString(0),
                                LeafName = reader.IsDBNull(1) ? null : reader.GetString(1),
                                Type = reader.IsDBNull(2) ? 1 : Convert.ToInt32(reader.GetValue(2)),
                                ModifiedUtc = reader.IsDBNull(3) ? (DateTime?)null : DateTime.SpecifyKind(Convert.ToDateTime(reader.GetValue(3)), DateTimeKind.Utc),
                                Length = reader.IsDBNull(4) ? 0 : Convert.ToInt64(reader.GetValue(4)),
                                CreatedUtc = reader.IsDBNull(6) ? (DateTime?)null : DateTime.SpecifyKind(Convert.ToDateTime(reader.GetValue(6)), DateTimeKind.Utc)
                            };
                            onRow(row, ct).GetAwaiter().GetResult();
                        }
                    }
                }
            }
            return System.Threading.Tasks.Task.CompletedTask;
        }

        private string? ResolveContentDbName(string configConn, string siteUrl)
        {
            using (var conn = new SqlConnection(configConn))
            {
                conn.Open();
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = FastScanDiscoverySql.ConfigDbContentDatabase;
                    cmd.CommandTimeout = _options.CommandTimeoutSeconds;
                    AddParam(cmd, "@SitePath", FastScanDiscoverySql.SiteMapPath(siteUrl));
                    return cmd.ExecuteScalar() as string;
                }
            }
        }

        /// <summary>配置库连接串：显式配置优先，否则读农场注册表（任何 Farm 服务器都有）。</summary>
        private string ResolveConfigDbConnectionString()
        {
            if (!string.IsNullOrWhiteSpace(_options.ConfigDbConnectionString))
                return _options.ConfigDbConnectionString!;

            var dsn = ReadFarmRegistryDsn();
            if (string.IsNullOrWhiteSpace(dsn))
                throw new InvalidOperationException(
                    "FastScan 需要内容库连接信息：请在 archiveagent.config.json 配置 FastScan.ConfigDbConnectionString，" +
                    "或在 Farm 服务器上确保注册表 HKLM\\SOFTWARE\\Microsoft\\Shared Tools\\Web Server Extensions\\16.0\\Secure\\ConfigDB 可读");

            var b = new SqlConnectionStringBuilder(dsn) { ConnectTimeout = 15 };
            if (!string.IsNullOrWhiteSpace(_options.SqlUser))
            {
                b.IntegratedSecurity = false;
                b.UserID = _options.SqlUser;
                b.Password = _options.SqlPassword ?? string.Empty;
            }
            return b.ConnectionString;
        }

        private static string? ReadFarmRegistryDsn()
        {
            const string key = @"SOFTWARE\Microsoft\Shared Tools\Web Server Extensions\16.0\Secure\ConfigDB";
            try
            {
                using (var k = Registry.LocalMachine.OpenSubKey(key))
                    return k?.GetValue("dsn") as string;
            }
            catch { return null; }
        }

        private string BuildContentDbConnectionString(string server, string dbName)
        {
            var b = new SqlConnectionStringBuilder
            {
                DataSource = server,
                InitialCatalog = dbName,
                ConnectTimeout = 15,
                MultipleActiveResultSets = false
            };
            if (string.IsNullOrWhiteSpace(_options.SqlUser))
            {
                b.IntegratedSecurity = true;
            }
            else
            {
                b.IntegratedSecurity = false;
                b.UserID = _options.SqlUser;
                b.Password = _options.SqlPassword ?? string.Empty;
            }
            return b.ConnectionString;
        }

        private static void AddParam(SqlCommand cmd, string name, object value)
        {
            var p = cmd.CreateParameter();
            p.ParameterName = name;
            p.Value = value ?? DBNull.Value;
            cmd.Parameters.Add(p);
        }
    }
}
