using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Monitoring.Domain.Models;
using Monitoring.Domain.Rules;
using Monitoring.Domain.Scoring;
using Monitoring.Infrastructure.Entities;

namespace Monitoring.Infrastructure;

/// <summary>
/// 数据库初始化与种子。
/// SeedBaselineAsync：生产必需的环境与内置预警规则。
/// SeedDemoAsync：贴合 PRD 10.2 的演示数据（finance/projectA/archive 三站点），用评分引擎计算真实评分，便于端到端验收。
/// </summary>
public static class DbSeeder
{
    private const long GB = 1024L * 1024 * 1024;

    public static async Task EnsureCreatedAsync(MonitoringDbContext db)
        => await db.Database.EnsureCreatedAsync();

    public static async Task SeedBaselineAsync(MonitoringDbContext db)
    {
        if (!await db.Environments.AnyAsync())
        {
            db.Environments.Add(new MonitoringEnvironment { Name = "生产", Code = "PROD", Description = "生产环境", IsActive = true });
            await db.SaveChangesAsync();
        }

        var existing = (await db.AlertRules.Select(r => r.RuleCode).ToListAsync()).ToHashSet();
        foreach (var def in BuiltInAlertRules.GetDefaults())
        {
            if (existing.Contains(def.RuleCode)) continue;
            db.AlertRules.Add(new AlertRule
            {
                RuleCode = def.RuleCode,
                RuleName = def.RuleName,
                ScopeType = def.ScopeType,
                MetricName = def.MetricName,
                Comparison = def.Comparison.ToString(),
                YellowThreshold = def.YellowThreshold,
                RedThreshold = def.RedThreshold,
                YellowCondition = def.YellowThreshold?.ToString(),
                RedCondition = def.RedThreshold?.ToString(),
                DurationMinutes = def.DurationMinutes,
                SilenceMinutes = def.SilenceMinutes,
                RecoveryPeriods = def.RecoveryPeriods,
                Unit = def.Unit,
                Enabled = def.Enabled
            });
        }
        await db.SaveChangesAsync();

        // 演示 Agent Token（生产应由管理员为每个 Agent 单独签发，此处便于联调与验收）
        if (!await db.AgentTokens.AnyAsync())
        {
            db.AgentTokens.Add(new AgentToken
            {
                AgentId = "WFE01",
                TokenHash = Sha256Hex("demo-agent-token"),
                ServerRole = "WFE",
                Enabled = true,
                CreatedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }
    }

    private static string Sha256Hex(string input)
    {
        using var sha = SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(Encoding.UTF8.GetBytes(input))).ToLowerInvariant();
    }

    public static async Task SeedDemoAsync(MonitoringDbContext db, DateTime asOfUtc)
    {
        if (await db.SiteCollections.AnyAsync())
        {
            await BindDemoTokenAsync(db);
            await SeedOperationalDemoIfMissingAsync(db, asOfUtc);
            return; // 幂等
        }

        var envId = (await db.Environments.FirstAsync()).Id;
        var today = asOfUtc.Date;

        // —— 服务器节点 ——
        var servers = new[]
        {
            new ServerNode { EnvironmentId = envId, ServerName = "WFE01", ServerRole = "WFE", Status = "Online", LastHeartbeat = asOfUtc, AgentId = "WFE01", AgentVersion = "1.0.0" },
            new ServerNode { EnvironmentId = envId, ServerName = "WFE02", ServerRole = "WFE", Status = "Online", LastHeartbeat = asOfUtc, AgentId = "WFE02", AgentVersion = "1.0.0" },
            new ServerNode { EnvironmentId = envId, ServerName = "APP01", ServerRole = "APP", Status = "Online", LastHeartbeat = asOfUtc, AgentId = "APP01", AgentVersion = "1.0.0" },
            new ServerNode { EnvironmentId = envId, ServerName = "SQL01", ServerRole = "SQL", Status = "Online", LastHeartbeat = asOfUtc },
            new ServerNode { EnvironmentId = envId, ServerName = "MONITOR01", ServerRole = "MONITOR", Status = "Online", LastHeartbeat = asOfUtc },
        };
        db.ServerNodes.AddRange(servers);
        await db.SaveChangesAsync();
        await BindDemoTokenAsync(db);
        var sqlServerId = servers.First(s => s.ServerRole == "SQL").Id;
        var wfe01Id = servers[0].Id;

        // —— Web Application ——
        var webApp = new WebApplication { EnvironmentId = envId, Name = "门户 Web 应用", Url = "https://sp.contoso.local", Host = "sp.contoso.local", AppPool = "SharePoint - 80", IsActive = true };
        db.WebApplications.Add(webApp);
        await db.SaveChangesAsync();

        // —— Content DB ——
        var db01 = new ContentDatabase { EnvironmentId = envId, DbName = "WSS_Content_01", SqlServer = "SQL01", WebApplicationId = webApp.Id, Status = "Online" };
        var db02 = new ContentDatabase { EnvironmentId = envId, DbName = "WSS_Content_02", SqlServer = "SQL01", WebApplicationId = webApp.Id, Status = "Online" };
        db.ContentDatabases.AddRange(db01, db02);
        await db.SaveChangesAsync();

        // —— Site Collection ——
        var finance = new SiteCollection { EnvironmentId = envId, Url = "https://sp.contoso.local/sites/finance", Host = "sp.contoso.local", Path = "/sites/finance", WebApplicationId = webApp.Id, ContentDatabaseId = db01.Id, Owner = "domain\\finance.admin", IsActive = true };
        var projectA = new SiteCollection { EnvironmentId = envId, Url = "https://sp.contoso.local/sites/projectA", Host = "sp.contoso.local", Path = "/sites/projectA", WebApplicationId = webApp.Id, ContentDatabaseId = db01.Id, Owner = "domain\\pm.a", IsActive = true };
        var archiveSite = new SiteCollection { EnvironmentId = envId, Url = "https://sp.contoso.local/sites/archive", Host = "sp.contoso.local", Path = "/sites/archive", WebApplicationId = webApp.Id, ContentDatabaseId = db02.Id, Owner = "domain\\records", IsActive = true };
        db.SiteCollections.AddRange(finance, projectA, archiveSite);
        await db.SaveChangesAsync();

        // —— Content DB 快照 ——
        db.ContentDbDailySnapshots.AddRange(
            new ContentDbDailySnapshot { SnapshotDate = today, ContentDatabaseId = db01.Id, DataSizeBytes = 206 * GB, LogSizeBytes = 20 * GB, SiteCount = 2, LargestSiteId = finance.Id, LargestSiteRatio = 0.61m, Growth30dBytes = 40 * GB, Projected90dBytes = 326 * GB, BackupDurationMin = 95, RiskLevel = "Red" },
            new ContentDbDailySnapshot { SnapshotDate = today, ContentDatabaseId = db02.Id, DataSizeBytes = 170 * GB, LogSizeBytes = 8 * GB, SiteCount = 1, LargestSiteId = archiveSite.Id, LargestSiteRatio = 0.76m, Growth30dBytes = 4 * GB, Projected90dBytes = 182 * GB, BackupDurationMin = 70, RiskLevel = "Yellow" });

        // —— Site 评分输入（贴合 PRD 10.2 三类结论）——
        var inputs = new (SiteCollection site, SiteScoreInput input, SiteDailySnapshot snap)[]
        {
            (finance, new SiteScoreInput
            {
                SiteCollectionId = finance.Id, SiteUrl = finance.Url,
                SiteStorageBytes = 126 * GB, SiteGrowth30dBytes = 22 * GB, SiteShareOfContentDb = 0.61,
                ContentDbSizeBytes = 206 * GB, RequestShareOfFarm = 0.34, SlowRequestShareOfFarm = 0.41,
                ContentDbBlockingPersistent = true, VersionRatio = 0.2, ColdData180dRatio = 0.1
            }, new SiteDailySnapshot { SnapshotDate = today, SiteCollectionId = finance.Id, ContentDatabaseId = db01.Id, StorageBytes = 126 * GB, Growth1dBytes = (long)(0.7 * GB), Growth30dBytes = 22 * GB, DocumentCount = 152000, LibraryCount = 24, ListCount = 60, VersionBytes = 25 * GB, RecycleBinBytes = 3 * GB, RequestCount30d = 3_400_000, ActiveUser30d = 820, SlowRequestCount30d = 41000, LastContentModified = asOfUtc.AddHours(-2) }),

            (projectA, new SiteScoreInput
            {
                SiteCollectionId = projectA.Id, SiteUrl = projectA.Url,
                SiteStorageBytes = 82 * GB, SiteGrowth30dBytes = 22 * GB, SiteShareOfContentDb = 0.40,
                ContentDbSizeBytes = 206 * GB, RequestShareOfFarm = 0.12, SlowRequestShareOfFarm = 0.15
            }, new SiteDailySnapshot { SnapshotDate = today, SiteCollectionId = projectA.Id, ContentDatabaseId = db01.Id, StorageBytes = 82 * GB, Growth1dBytes = (long)(0.6 * GB), Growth30dBytes = 22 * GB, DocumentCount = 64000, LibraryCount = 12, ListCount = 28, VersionBytes = 10 * GB, RecycleBinBytes = 1 * GB, RequestCount30d = 1_200_000, ActiveUser30d = 240, SlowRequestCount30d = 15000, LastContentModified = asOfUtc.AddHours(-6) }),

            (archiveSite, new SiteScoreInput
            {
                SiteCollectionId = archiveSite.Id, SiteUrl = archiveSite.Url,
                SiteStorageBytes = 130 * GB, SiteGrowth30dBytes = 3 * GB, SiteShareOfContentDb = 0.76,
                ContentDbSizeBytes = 170 * GB, RequestShareOfFarm = 0.02, SlowRequestShareOfFarm = 0.01,
                ColdData180dRatio = 0.7
            }, new SiteDailySnapshot { SnapshotDate = today, SiteCollectionId = archiveSite.Id, ContentDatabaseId = db02.Id, StorageBytes = 130 * GB, Growth1dBytes = (long)(0.1 * GB), Growth30dBytes = 3 * GB, DocumentCount = 98000, LibraryCount = 8, ListCount = 14, VersionBytes = 6 * GB, RecycleBinBytes = 2 * GB, RequestCount30d = 40000, ActiveUser30d = 12, SlowRequestCount30d = 200, LastContentModified = asOfUtc.AddDays(-210) }),
        };

        var scorer = new SiteRiskScorer();
        foreach (var (site, input, snap) in inputs)
        {
            var score = scorer.Score(input);
            snap.RiskScore = (decimal)score.TotalScore;
            snap.Recommendation = score.RecommendationLabel;
            snap.RecommendationReason = score.RecommendationReason;
            db.SiteDailySnapshots.Add(snap);

            db.SiteRiskScores.Add(new SiteRiskScoreDaily
            {
                ScoreDate = today,
                SiteCollectionId = site.Id,
                CapacityScore = (decimal)score.CapacityScore,
                GrowthScore = (decimal)score.GrowthScore,
                TrafficScore = (decimal)score.TrafficScore,
                SlowRequestScore = (decimal)score.SlowRequestScore,
                SqlPressureScore = (decimal)score.SqlPressureScore,
                OperationScore = (decimal)score.OperationScore,
                GovernanceScore = (decimal)score.GovernanceScore,
                TotalScore = (decimal)score.TotalScore,
                Recommendation = score.RecommendationLabel,
                ReasonJson = score.ReasonJson
            });

            // —— 最近 30 天历史趋势：让 Site 详情的「风险评分趋势 / 容量趋势」有曲线可看 ——
            var todayTotal = (decimal)score.TotalScore;
            for (int daysAgo = 1; daysAgo <= 29; daysAgo++)
            {
                var d = today.AddDays(-daysAgo);
                var f = 1m - 0.006m * daysAgo;                       // 越早越低，线性上升到今天（持续增长/恶化）
                var wob = (((daysAgo * 7) % 5) - 2) * 0.5m;          // 轻微波动，曲线更自然
                db.SiteDailySnapshots.Add(new SiteDailySnapshot
                {
                    SnapshotDate = d, SiteCollectionId = site.Id, ContentDatabaseId = snap.ContentDatabaseId,
                    StorageBytes = (long)(snap.StorageBytes * f),
                    Growth1dBytes = snap.Growth1dBytes, Growth30dBytes = (long)(snap.Growth30dBytes * f),
                    DocumentCount = snap.DocumentCount, LibraryCount = snap.LibraryCount, ListCount = snap.ListCount,
                    VersionBytes = (long)(snap.VersionBytes * f), RecycleBinBytes = snap.RecycleBinBytes,
                    RequestCount30d = snap.RequestCount30d, ActiveUser30d = snap.ActiveUser30d,
                    SlowRequestCount30d = snap.SlowRequestCount30d, LastContentModified = snap.LastContentModified,
                    RiskScore = Math.Round(todayTotal * f, 1), Recommendation = snap.Recommendation, RecommendationReason = snap.RecommendationReason
                });
                db.SiteRiskScores.Add(new SiteRiskScoreDaily
                {
                    ScoreDate = d, SiteCollectionId = site.Id,
                    CapacityScore = (decimal)score.CapacityScore * f,
                    GrowthScore = (decimal)score.GrowthScore * f,
                    TrafficScore = (decimal)score.TrafficScore * f,
                    SlowRequestScore = (decimal)score.SlowRequestScore * f,
                    SqlPressureScore = (decimal)score.SqlPressureScore * f,
                    OperationScore = (decimal)score.OperationScore * f,
                    GovernanceScore = (decimal)score.GovernanceScore * f,
                    TotalScore = Math.Round(todayTotal * f + wob, 1),
                    Recommendation = score.RecommendationLabel, ReasonJson = score.ReasonJson
                });
            }
        }
        await db.SaveChangesAsync();

        await SeedRequestSummariesAsync(db, envId, wfe01Id, webApp.Id, finance.Id, projectA.Id, archiveSite.Id, asOfUtc);
        await SeedOperationalDemoIfMissingAsync(db, asOfUtc);
        await SeedSqlMetricsAsync(db, sqlServerId, asOfUtc);
        await SeedAlertsAsync(db, finance, db01, asOfUtc);
        await SeedArchiveAsync(db, archiveSite, asOfUtc);
    }

    private static async Task BindDemoTokenAsync(MonitoringDbContext db)
    {
        var demoHash = Sha256Hex("demo-agent-token");
        var token = await db.AgentTokens.FirstOrDefaultAsync(t => t.TokenHash == demoHash);
        var node = await db.ServerNodes.FirstOrDefaultAsync(s => s.AgentId == "WFE01");
        if (token == null || node == null) return;

        // 兼容早期演示库中的 DEMO-AGENT：演示 Token 固定绑定到 WFE01。
        token.AgentId = "WFE01";
        token.ServerNodeId = node.Id;
        await db.SaveChangesAsync();
    }

    /// <summary>访问排行、工具行为、服务器性能和统一错误中心的演示数据；各表独立幂等。</summary>
    private static async Task SeedOperationalDemoIfMissingAsync(MonitoringDbContext db, DateTime asOfUtc)
    {
        var finance = await db.SiteCollections.FirstOrDefaultAsync(x => x.Path == "/sites/finance");
        var project = await db.SiteCollections.FirstOrDefaultAsync(x => x.Path == "/sites/projectA");
        var wfe01 = await db.ServerNodes.FirstOrDefaultAsync(x => x.ServerName == "WFE01");
        var wfe02 = await db.ServerNodes.FirstOrDefaultAsync(x => x.ServerName == "WFE02");
        if (finance == null || project == null || wfe01 == null) return;
        var envId = finance.EnvironmentId;
        var webAppId = finance.WebApplicationId;
        var bucket = new DateTime(asOfUtc.Ticks - asOfUtc.Ticks % TimeSpan.FromMinutes(5).Ticks, DateTimeKind.Utc);

        if (!await db.IisUserActivities.AnyAsync())
        {
            var rows = new List<IisUserActivity5min>();
            for (var i = 0; i < 36; i++) // 近 3 小时，足以看趋势和 10 分钟峰值
            {
                var time = bucket.AddMinutes(-5 * i);
                rows.Add(DemoActivity(time, envId, wfe01.Id, webAppId, finance.Id,
                    "domain\\alice", "192.0.2.12", "Browser", "Page", 240, 235, 5, 4, 1, 0, 0, 38, 48 * 1024 * 1024L,
                    "/sites/finance/SitePages/Home.aspx", "Mozilla/5.0 Edg/126"));
                rows.Add(DemoActivity(time, envId, wfe01.Id, webAppId, project.Id,
                    "domain\\bob", "192.0.2.13", "Browser", "Document", 145, 142, 3, 3, 0, 0, 0, 24, 120 * 1024 * 1024L,
                    "/sites/projectA/Shared Documents/Plan.xlsx", "Mozilla/5.0 Chrome/126"));
                rows.Add(DemoActivity(time, envId, wfe01.Id, webAppId, finance.Id,
                    "domain\\migration.user", "192.0.2.14", "WindowsWebDav", "WebDavRead", 540, 532, 8, 7, 1, 540, 0, 310, 680 * 1024 * 1024L,
                    "/sites/finance/Shared Documents", "Microsoft-WebDAV-MiniRedir/10.0"));
                rows.Add(DemoActivity(time, envId, wfe01.Id, webAppId, finance.Id,
                    "domain\\migration.user", "192.0.2.14", "WindowsWebDav", "WebDavWrite", 110, 106, 4, 3, 1, 110, 110, 85, 22 * 1024 * 1024L,
                    "/sites/finance/Shared Documents/import-001.xlsx", "Microsoft-WebDAV-MiniRedir/10.0"));
                rows.Add(DemoActivity(time, envId, wfe01.Id, webAppId, project.Id,
                    "domain\\sp.admin", "192.0.2.15", "PnPPowerShell", "ApiRead", 300, 298, 2, 2, 0, 0, 0, 92, 18 * 1024 * 1024L,
                    "/sites/projectA/_api/web/lists", "PnP.PowerShell/2.4" , isAutomation: true));
                rows.Add(DemoActivity(time, envId, wfe01.Id, webAppId, project.Id,
                    "domain\\sp.admin", "192.0.2.15", "PnPPowerShell", "ApiWrite", 50, 48, 2, 1, 1, 0, 50, 31, 4 * 1024 * 1024L,
                    "/sites/projectA/_api/web/lists", "PnP.PowerShell/2.4", isAutomation: true));
                rows.Add(DemoActivity(time, envId, wfe01.Id, webAppId, finance.Id,
                    "(anonymous)", "192.0.2.16", "Browser", "Static", 80, 45, 35, 35, 0, 0, 0, 10, 2 * 1024 * 1024L,
                    "/_layouts/15/images/favicon.ico", "Mozilla/5.0"));
            }
            db.IisUserActivities.AddRange(rows);
            await db.SaveChangesAsync();
        }

        if (!await db.ServerPerfs.AnyAsync())
        {
            var rows = new List<ServerPerf1min>();
            for (var i = 0; i < 180; i++)
            {
                var time = asOfUtc.AddMinutes(-i);
                rows.Add(new ServerPerf1min
                {
                    CollectTime = time, ServerId = wfe01.Id,
                    CpuPercent = (decimal)(62 + 18 * Math.Sin(i / 9d) + (i < 8 ? 20 : 0)), ProcessorQueueLength = i < 8 ? 6 : 1.5m,
                    MemoryAvailableMb = 6144 - i, MemoryAvailablePercent = i < 8 ? 14 : 28,
                    DiskFreePercentMin = 18.5m, IisCurrentConnections = 760 + (i % 120),
                    AspnetRequestsQueued = i < 8 ? 160 : i % 20, AspnetRequestWaitTimeMs = i < 8 ? 1800 : 80
                });
                if (wfe02 != null)
                    rows.Add(new ServerPerf1min
                    {
                        CollectTime = time, ServerId = wfe02.Id, CpuPercent = (decimal)(38 + 9 * Math.Sin(i / 12d)), ProcessorQueueLength = 0.8m,
                        MemoryAvailableMb = 10240, MemoryAvailablePercent = 48, DiskFreePercentMin = 42,
                        IisCurrentConnections = 430 + i % 50, AspnetRequestsQueued = 0, AspnetRequestWaitTimeMs = 25
                    });
            }
            db.ServerPerfs.AddRange(rows);
            await db.SaveChangesAsync();
        }

        if (!await db.AppPoolStatuses.AnyAsync())
        {
            db.AppPoolStatuses.AddRange(
                new AppPoolStatusRow { ServerId = wfe01.Id, CollectTime = asOfUtc, Name = "SharePoint - 80", State = "Started", ProcessId = 8420, UnplannedRecycleCount24h = 1 },
                new AppPoolStatusRow { ServerId = wfe01.Id, CollectTime = asOfUtc, Name = "SecurityTokenServiceApplicationPool", State = "Started", ProcessId = 9132 });
        }
        if (!await db.WindowsServiceStatuses.AnyAsync())
        {
            var serviceNames = new[] { "SPTimerV4", "SPAdminV4", "W3SVC", "WAS", "SPSearchHostController", "OSearch16" };
            db.WindowsServiceStatuses.AddRange(serviceNames.Select(x => new WindowsServiceStatusRow
            { ServerId = wfe01.Id, CollectTime = asOfUtc, ServiceName = x, DisplayName = x, Status = x == "OSearch16" ? "Stopped" : "Running" }));
        }

        if (!await db.IisRequestRaws.AnyAsync())
        {
            var statuses = new[] { 401, 404, 500, 503, 500 };
            db.IisRequestRaws.AddRange(statuses.Select((status, index) => new IisRequestRaw
            {
                ServerId = wfe01.Id, RequestTime = asOfUtc.AddMinutes(-index * 3), CsHost = "sp.contoso.local", CsMethod = "GET",
                UriStem = index == 1 ? "/sites/finance/missing.aspx" : "/sites/finance/_api/web", Username = index == 0 ? null : "domain\\alice",
                ClientIp = "192.0.2.12", UserAgent = "Mozilla/5.0", Action = "ApiRead", StatusCode = status,
                TimeTakenMs = status >= 500 ? 3200 : 120, RequestType = "RestApi", SiteCollectionId = finance.Id,
                LineKey = Sha256Hex($"demo-iis-{status}-{index}"), IsAnomaly = status != 401
            }));
        }
        if (!await db.UlsLogRaws.AnyAsync())
        {
            db.UlsLogRaws.AddRange(
                new UlsLogRaw { ServerId = wfe01.Id, Timestamp = asOfUtc.AddMinutes(-4), Process = "w3wp.exe", Product = "SharePoint Foundation", Category = "Database", Level = "Unexpected", CorrelationId = "9b5e-demo-0001", Message = "SqlException: Timeout expired while executing request", OccurrenceCount = 7, LineKey = Sha256Hex("demo-uls-1") },
                new UlsLogRaw { ServerId = wfe01.Id, Timestamp = asOfUtc.AddMinutes(-11), Process = "OWSTIMER.EXE", Product = "SharePoint Foundation", Category = "Timer", Level = "Error", CorrelationId = "9b5e-demo-0002", Message = "Timer job execution failed", OccurrenceCount = 2, LineKey = Sha256Hex("demo-uls-2") });
        }
        if (!await db.EventLogRaws.AnyAsync())
        {
            db.EventLogRaws.AddRange(
                new EventLogRaw { ServerId = wfe01.Id, TimeCreated = asOfUtc.AddMinutes(-6), LogName = "Application", EventId = 6398, Provider = "SharePoint Foundation", Level = 2, MachineName = "WFE01", Message = "The Execute method of job definition threw an exception.", LineKey = Sha256Hex("demo-event-1") },
                new EventLogRaw { ServerId = wfe01.Id, TimeCreated = asOfUtc.AddMinutes(-17), LogName = "System", EventId = 7031, Provider = "Service Control Manager", Level = 1, MachineName = "WFE01", Message = "The SharePoint Search service terminated unexpectedly.", LineKey = Sha256Hex("demo-event-2") });
        }
        await db.SaveChangesAsync();
    }

    private static IisUserActivity5min DemoActivity(DateTime bucket, long envId, long serverId, long? webAppId, long siteId,
        string username, string clientIp, string clientFamily, string actionGroup,
        long requests, long successes, long failures, long error4xx, long error5xx, long webDav, long writes,
        int distinctUris, long bytesSent, string sampleUri, string userAgent, bool isAutomation = false)
    {
        var row = new IisUserActivity5min
        {
            BucketStart = bucket, EnvironmentId = envId, ServerId = serverId, WebApplicationId = webAppId, SiteCollectionId = siteId,
            Username = username, ClientIp = clientIp, ClientFamily = clientFamily, ClientConfidence = "High", ActionGroup = actionGroup,
            IsWebDav = clientFamily.Contains("WebDav", StringComparison.OrdinalIgnoreCase), IsAutomation = isAutomation,
            RequestCount = requests, SuccessCount = successes, FailureCount = failures, Error4xxCount = error4xx, Error5xxCount = error5xx,
            WebDavOperationCount = webDav, WriteOperationCount = writes, DistinctUriCount = distinctUris,
            BytesSent = bytesSent, BytesReceived = writes * 256 * 1024, FirstSeenUtc = bucket, LastSeenUtc = bucket.AddMinutes(4),
            SampleUri = sampleUri, SampleUserAgent = userAgent
        };
        row.GroupKey = Sha256Hex(string.Join("|", row.ServerId, row.BucketStart.ToUniversalTime().Ticks,
            row.WebApplicationId, row.SiteCollectionId, row.Username, row.ClientIp,
            row.ClientFamily, row.ClientConfidence, row.ActionGroup, row.IsWebDav, row.IsAutomation));
        return row;
    }

    private static async Task SeedRequestSummariesAsync(MonitoringDbContext db, long envId, long serverId, long webAppId,
        long financeId, long projectAId, long archiveId, DateTime asOfUtc)
    {
        var bucket = new DateTime(asOfUtc.Ticks - asOfUtc.Ticks % TimeSpan.FromMinutes(5).Ticks, DateTimeKind.Utc);
        var rows = new List<Request5minSummary>();
        for (var i = 0; i < 12; i++) // 最近 1 小时
        {
            var b = bucket.AddMinutes(-5 * i);
            rows.Add(new Request5minSummary { BucketStart = b, EnvironmentId = envId, ServerId = serverId, WebApplicationId = webAppId, SiteCollectionId = financeId, RequestType = "Page", RequestCount = 3400, Error5xxCount = 12, Status503Count = 2, AvgMs = 980, P95Ms = 2600, P99Ms = 5200, MaxMs = 8000, BytesSent = 1_200_000, UniqueUserCount = 180 });
            rows.Add(new Request5minSummary { BucketStart = b, EnvironmentId = envId, ServerId = serverId, WebApplicationId = webAppId, SiteCollectionId = financeId, RequestType = "RestApi", RequestCount = 2200, Error5xxCount = 8, AvgMs = 1200, P95Ms = 3100, P99Ms = 6000, MaxMs = 9000, BytesSent = 800_000, UniqueUserCount = 90 });
            rows.Add(new Request5minSummary { BucketStart = b, EnvironmentId = envId, ServerId = serverId, WebApplicationId = webAppId, SiteCollectionId = projectAId, RequestType = "Page", RequestCount = 1200, Error5xxCount = 2, AvgMs = 600, P95Ms = 1500, P99Ms = 2800, MaxMs = 4000, BytesSent = 400_000, UniqueUserCount = 60 });
            rows.Add(new Request5minSummary { BucketStart = b, EnvironmentId = envId, ServerId = serverId, WebApplicationId = webAppId, SiteCollectionId = archiveId, RequestType = "Page", RequestCount = 40, AvgMs = 300, P95Ms = 700, P99Ms = 1200, MaxMs = 1500, BytesSent = 20_000, UniqueUserCount = 5 });
        }
        db.Request5minSummaries.AddRange(rows);
        await db.SaveChangesAsync();
    }

    private static async Task SeedSqlMetricsAsync(MonitoringDbContext db, long sqlServerId, DateTime asOfUtc)
    {
        var t = asOfUtc;
        db.SqlConnections.AddRange(
            new SqlConnection1min { CollectTime = t, SqlServerId = sqlServerId, DatabaseName = "WSS_Content_01", HostName = "WFE01", LoginName = "domain\\sp_farm", ProgramName = ".Net SqlClient Data Provider", Status = "sleeping", ConnectionCount = 420 },
            new SqlConnection1min { CollectTime = t, SqlServerId = sqlServerId, DatabaseName = "WSS_Content_01", HostName = "WFE02", LoginName = "domain\\sp_farm", ProgramName = ".Net SqlClient Data Provider", Status = "running", ConnectionCount = 180 },
            new SqlConnection1min { CollectTime = t, SqlServerId = sqlServerId, DatabaseName = "WSS_Content_02", HostName = "WFE01", LoginName = "domain\\sp_farm", ProgramName = ".Net SqlClient Data Provider", Status = "sleeping", ConnectionCount = 60 });

        db.SqlRequests.Add(new SqlRequest1min { CollectTime = t, SqlServerId = sqlServerId, DatabaseName = "WSS_Content_01", ActiveRequests = 42, BlockedSessions = 6, MaxBlockingSeconds = 186, TotalCpuMs = 120000, TotalElapsedMs = 300000, TotalReads = 500000, TotalWrites = 12000 });

        db.SqlFileIos.Add(new SqlFileIo1min { CollectTime = t, SqlServerId = sqlServerId, DatabaseName = "WSS_Content_01", FileType = "ROWS", PhysicalName = "E:\\Data\\WSS_Content_01.mdf", ReadLatencyMs = 22.5m, WriteLatencyMs = 8.0m, SizeOnDiskBytes = 206 * GB });

        db.SqlWaitDeltas.AddRange(
            new SqlWaitDelta5min { BucketStart = t, SqlServerId = sqlServerId, WaitType = "PAGEIOLATCH_SH", WaitingTasksDelta = 1200, WaitTimeMsDelta = 45000, SignalWaitTimeMsDelta = 800 },
            new SqlWaitDelta5min { BucketStart = t, SqlServerId = sqlServerId, WaitType = "LCK_M_X", WaitingTasksDelta = 60, WaitTimeMsDelta = 186000, SignalWaitTimeMsDelta = 400 },
            new SqlWaitDelta5min { BucketStart = t, SqlServerId = sqlServerId, WaitType = "WRITELOG", WaitingTasksDelta = 900, WaitTimeMsDelta = 12000, SignalWaitTimeMsDelta = 200 });

        await db.SaveChangesAsync();
    }

    private static async Task SeedAlertsAsync(MonitoringDbContext db, SiteCollection finance, ContentDatabase db01, DateTime asOfUtc)
    {
        var blockingRule = await db.AlertRules.FirstOrDefaultAsync(r => r.RuleCode == "SQL_BLOCKING_CHAIN");
        var dbSizeRule = await db.AlertRules.FirstOrDefaultAsync(r => r.RuleCode == "CONTENT_DB_SIZE");
        var pageSlowRule = await db.AlertRules.FirstOrDefaultAsync(r => r.RuleCode == "PAGE_P95_SLOW");

        if (blockingRule != null)
            db.AlertEvents.Add(new AlertEvent { RuleId = blockingRule.Id, AlertLevel = "Red", ObjectType = "DB", ObjectId = db01.Id, ObjectName = "WSS_Content_01", CurrentValue = "186s", ThresholdValue = "60s", FirstTriggeredAt = asOfUtc.AddMinutes(-20), LastTriggeredAt = asOfUtc, Status = "Open", Summary = "SQL 阻塞链超过 60 秒", Detail = "最大阻塞时长 186 秒，影响 /sites/finance" });

        if (dbSizeRule != null)
            db.AlertEvents.Add(new AlertEvent { RuleId = dbSizeRule.Id, AlertLevel = "Red", ObjectType = "DB", ObjectId = db01.Id, ObjectName = "WSS_Content_01", CurrentValue = "206GB", ThresholdValue = "200GB", FirstTriggeredAt = asOfUtc.AddHours(-26), LastTriggeredAt = asOfUtc, Status = "Open", Summary = "Content DB 容量超过 200GB" });

        if (pageSlowRule != null)
            db.AlertEvents.Add(new AlertEvent { RuleId = pageSlowRule.Id, AlertLevel = "Yellow", ObjectType = "Site", ObjectId = finance.Id, ObjectName = "/sites/finance", CurrentValue = "2600ms", ThresholdValue = "2000ms", FirstTriggeredAt = asOfUtc.AddMinutes(-35), LastTriggeredAt = asOfUtc, Status = "Open", Summary = "页面 P95 慢请求" });

        // —— 最近 30 天已闭环的历史预警：让预警中心的 MTTA/MTTR（确认/恢复时长）有真实可看的统计 ——
        var pool = new List<(long ruleId, string objType, long objId, string objName, string cur, string thr, string summary, string level)>();
        if (blockingRule != null) pool.Add((blockingRule.Id, "DB", db01.Id, "WSS_Content_01", "120s", "60s", "SQL 阻塞链超过 60 秒", "Red"));
        if (dbSizeRule != null) pool.Add((dbSizeRule.Id, "DB", db01.Id, "WSS_Content_01", "204GB", "200GB", "Content DB 容量超过 200GB", "Red"));
        if (pageSlowRule != null) pool.Add((pageSlowRule.Id, "Site", finance.Id, "/sites/finance", "2300ms", "2000ms", "页面 P95 慢请求", "Yellow"));
        if (pool.Count > 0)
        {
            for (int i = 0; i < 12; i++)
            {
                var pk = pool[i % pool.Count];
                var first = asOfUtc.AddDays(-(i * 2 + 2)).AddHours(-(i % 5));
                var ackGap = 6 + (i * 7) % 28;          // 确认时长 6~33 分钟
                var resolveGap = 75 + (i * 53) % 280;   // 恢复时长 75~355 分钟
                var acked = first.AddMinutes(ackGap);
                var resolved = first.AddMinutes(resolveGap);
                var manualClose = i % 2 == 1;           // 一半人工关闭、一半自动恢复
                db.AlertEvents.Add(new AlertEvent
                {
                    RuleId = pk.ruleId, AlertLevel = pk.level, ObjectType = pk.objType, ObjectId = pk.objId, ObjectName = pk.objName,
                    CurrentValue = pk.cur, ThresholdValue = pk.thr,
                    FirstTriggeredAt = first, LastTriggeredAt = resolved,
                    AckedAt = acked, AckComment = "已通知值班 DBA 处理",
                    ResolvedAt = manualClose ? (DateTime?)null : resolved,
                    ClosedAt = manualClose ? resolved : (DateTime?)null,
                    Status = manualClose ? "Closed" : "Resolved",
                    Summary = pk.summary
                });
            }
        }

        await db.SaveChangesAsync();
    }

    private static async Task SeedArchiveAsync(MonitoringDbContext db, SiteCollection archiveSite, DateTime asOfUtc)
    {
        var policy = new ArchivePolicy
        {
            Name = "归档试点-archive 站点冷数据",
            ScopeSiteUrl = archiveSite.Url,
            FolderPath = "Shared Documents",
            LastModifiedDays = 180,
            MinFileSizeMb = 50,
            IncludeExtensions = ".zip,.bak,.mp4,.iso",
            ExcludePaths = "/Legal,/Records",
            RequireApproval = true,
            Enabled = true,
            CreatedBy = "domain\\sp.admin",
            CreatedAt = asOfUtc,
            UpdatedAt = asOfUtc
        };
        db.ArchivePolicies.Add(policy);
        await db.SaveChangesAsync();

        // 两个候选 + 一个已归档项
        db.ArchiveItems.AddRange(
            new ArchiveItem { ArchiveId = "ARC-DEMO-000001", PolicyId = policy.Id, FarmId = "SP2019-FARM-01", SiteUrl = archiveSite.Url, ListId = Guid.NewGuid(), ItemId = 1024, FileUniqueId = Guid.NewGuid(), OriginalUrl = "/sites/archive/Shared Documents/old-build.zip", FileName = "old-build.zip", FileLength = 800L * 1024 * 1024, ContentType = "Document", Author = "domain\\user1", CreatedTime = asOfUtc.AddDays(-400), ModifiedTime = asOfUtc.AddDays(-300), Status = "Candidate" },
            new ArchiveItem { ArchiveId = "ARC-DEMO-000002", PolicyId = policy.Id, FarmId = "SP2019-FARM-01", SiteUrl = archiveSite.Url, ListId = Guid.NewGuid(), ItemId = 1025, FileUniqueId = Guid.NewGuid(), OriginalUrl = "/sites/archive/Shared Documents/training.mp4", FileName = "training.mp4", FileLength = 1200L * 1024 * 1024, ContentType = "Document", Author = "domain\\user2", CreatedTime = asOfUtc.AddDays(-500), ModifiedTime = asOfUtc.AddDays(-260), Status = "Candidate" });

        var archived = new ArchiveItem
        {
            ArchiveId = "ARC-DEMO-000003", PolicyId = policy.Id, FarmId = "SP2019-FARM-01", SiteUrl = archiveSite.Url,
            ListId = Guid.NewGuid(), ItemId = 980, FileUniqueId = Guid.NewGuid(),
            OriginalUrl = "/sites/archive/Shared Documents/disk-image.iso", FileName = "disk-image.iso",
            FileLength = 2200L * 1024 * 1024, Sha256 = new string('a', 64), ContentType = "Document",
            Author = "domain\\user3", CreatedTime = asOfUtc.AddDays(-600), ModifiedTime = asOfUtc.AddDays(-365),
            StoragePath = "\\\\archive-nas\\sp2019\\2026\\05\\31\\ARC-DEMO-000003.bin",
            ManifestPath = "\\\\archive-nas\\sp2019\\2026\\05\\31\\ARC-DEMO-000003.json",
            ShortcutUrl = "https://monitor.contoso.local/archive/restore?archiveId=ARC-DEMO-000003",
            Status = "Archived", ArchivedAt = asOfUtc.AddDays(-3)
        };
        db.ArchiveItems.Add(archived);

        var job = new ArchiveJob { JobType = "Archive", ArchiveId = archived.ArchiveId, Status = "Archived", Priority = 0, RequestedBy = "domain\\sp.admin", RequestedAt = asOfUtc.AddDays(-3), StartedAt = asOfUtc.AddDays(-3), FinishedAt = asOfUtc.AddDays(-3) };
        db.ArchiveJobs.Add(job);
        await db.SaveChangesAsync();

        db.ArchiveEvents.AddRange(
            new ArchiveEvent { ArchiveId = archived.ArchiveId, JobId = job.Id, EventType = "Archived", Actor = "ArchiveAgent@APP01", Source = "Agent", Message = "文件已归档并校验 SHA256，占位快捷方式已创建", CreatedAt = asOfUtc.AddDays(-3) });
        await db.SaveChangesAsync();
    }
}
