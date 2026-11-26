using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Monitoring.Infrastructure;
using Monitoring.Infrastructure.Entities;
using Monitoring.Worker.Jobs;
using Xunit;

namespace Monitoring.Api.Tests;

public class WorkerJobsTests : IDisposable
{
	private readonly string _dbName;

	private readonly DbContextOptions<MonitoringDbContext> _options;

	private static readonly DateTime AsOf = new DateTime(2026, 5, 31, 12, 0, 0, DateTimeKind.Utc);

	public WorkerJobsTests()
	{
		_dbName = $"SPM_Test_{Guid.NewGuid():N}";
		TestSqlServer.CreateDatabase(_dbName);
		_options = new DbContextOptionsBuilder<MonitoringDbContext>().UseSqlServer(TestSqlServer.ConnectionString(_dbName)).UseSnakeCaseNamingConvention().Options;
	}

	private MonitoringDbContext Db()
	{
		return new MonitoringDbContext(_options);
	}

	private async Task SeedAsync()
	{
		MonitoringDbContext db = Db();
		try
		{
			await DbSeeder.EnsureCreatedAsync(db);
			await DbSeeder.SeedBaselineAsync(db);
			await DbSeeder.SeedDemoAsync(db, AsOf);
		}
		finally
		{
			if (db != null)
			{
				await db.DisposeAsync();
			}
		}
	}

	[Fact]
	public async Task MetricAggregation_AggregatesRawToSummary()
	{
		await SeedAsync();
		DateTime windowStart = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
		DateTime windowEnd = windowStart.AddMinutes(5.0);
		MonitoringDbContext db = Db();
		try
		{
			SiteCollection finance = await db.SiteCollections.FirstAsync((SiteCollection s) => s.Path == "/sites/finance");
			for (int i = 0; i < 3; i++)
			{
				db.IisRequestRaws.Add(new IisRequestRaw
				{
					ServerId = 1L,
					RequestTime = windowStart.AddSeconds(30 * i),
					UriStem = "/sites/finance/Pages/default.aspx",
					StatusCode = ((i == 2) ? 500 : 200),
					TimeTakenMs = 100 * (i + 1),
					BytesSent = 1000L,
					RequestType = "Page",
					SiteCollectionId = finance.Id,
					Username = "u" + i,
					LineKey = "wk-" + Guid.NewGuid().ToString("N")
				});
			}
			await db.SaveChangesAsync();
			Assert.True(await new MetricAggregationJob().RunAsync(db, windowStart, windowEnd) >= 1);
		}
		finally
		{
			if (db != null)
			{
				await db.DisposeAsync();
			}
		}
		MonitoringDbContext db2 = Db();
		try
		{
			Request5minSummary summary = await db2.Request5minSummaries.FirstAsync((Request5minSummary s) => s.BucketStart == windowStart && s.RequestType == "Page");
			Assert.Equal(3L, summary.RequestCount);
			Assert.Equal(1L, summary.Error5xxCount);
			Assert.Equal(3, summary.UniqueUserCount);
		}
		finally
		{
			if (db2 != null)
			{
				await db2.DisposeAsync();
			}
		}
	}

	[Fact]
	public async Task SiteRiskScore_ComputesFromDb_FinanceHighPriority()
	{
		await SeedAsync();
		MonitoringDbContext db = Db();
		try
		{
			Assert.Equal(3, await new SiteRiskScoreJob().RunAsync(db, AsOf));
		}
		finally
		{
			if (db != null)
			{
				await db.DisposeAsync();
			}
		}
		MonitoringDbContext db2 = Db();
		try
		{
			SiteCollection finance = await db2.SiteCollections.FirstAsync((SiteCollection s) => s.Path == "/sites/finance");
			SiteRiskScoreDaily score = await db2.SiteRiskScores.FirstAsync((SiteRiskScoreDaily s) => s.SiteCollectionId == finance.Id && s.ScoreDate == AsOf.Date);
			Assert.True(score.TotalScore > 85m);
			Assert.Equal("高优先级拆分", score.Recommendation);
			SiteCollection archive = await db2.SiteCollections.FirstAsync((SiteCollection s) => s.Path == "/sites/archive");
			Assert.Equal("优先归档冷数据", (await db2.SiteRiskScores.FirstAsync((SiteRiskScoreDaily s) => s.SiteCollectionId == archive.Id && s.ScoreDate == AsOf.Date)).Recommendation);
		}
		finally
		{
			if (db2 != null)
			{
				await db2.DisposeAsync();
			}
		}
	}

	[Fact]
	public async Task ContentDbForecast_UpdatesProjectionAndRisk()
	{
		await SeedAsync();
		MonitoringDbContext db = Db();
		try
		{
			Assert.Equal(2, await new ContentDbForecastJob().RunAsync(db));
		}
		finally
		{
			if (db != null)
			{
				await db.DisposeAsync();
			}
		}
		MonitoringDbContext db2 = Db();
		try
		{
			ContentDatabase db3 = await db2.ContentDatabases.FirstAsync((ContentDatabase c) => c.DbName == "WSS_Content_01");
			ContentDbDailySnapshot snap = await db2.ContentDbDailySnapshots.FirstAsync((ContentDbDailySnapshot s) => s.ContentDatabaseId == db3.Id);
			Assert.True(snap.Projected90dBytes >= snap.DataSizeBytes);
			Assert.Equal("Red", snap.RiskLevel);
		}
		finally
		{
			if (db2 != null)
			{
				await db2.DisposeAsync();
			}
		}
	}

	[Fact]
	public async Task AlertEvaluation_BaselineRule_RaisesWhenAboveMultiple()
	{
		MonitoringDbContext db = Db();
		try
		{
			await DbSeeder.EnsureCreatedAsync(db);
			await DbSeeder.SeedBaselineAsync(db);
			MonitoringEnvironment env = await db.Environments.FirstAsync();
			ServerNode server = new ServerNode
			{
				EnvironmentId = env.Id,
				ServerName = "WFE-BASE",
				ServerRole = "WFE",
				Status = "Online"
			};
			db.ServerNodes.Add(server);
			await db.SaveChangesAsync();
			for (int week = 1; week <= 4; week++)
			{
				for (int j = 0; j < 2; j++)
				{
					db.ServerPerfs.Add(new ServerPerf1min
					{
						ServerId = server.Id,
						CollectTime = AsOf.AddDays(-7 * week).AddMinutes(j * 5),
						IisCurrentConnections = 100,
						CpuPercent = 10m,
						MemoryAvailablePercent = 50m,
						DiskFreePercentMin = 50m
					});
				}
			}
			await db.SaveChangesAsync();
			await new BaselineCalculationJob().RunAsync(db, AsOf);
			db.ServerPerfs.Add(new ServerPerf1min
			{
				ServerId = server.Id,
				CollectTime = AsOf,
				IisCurrentConnections = 300,
				CpuPercent = 10m,
				MemoryAvailablePercent = 50m,
				DiskFreePercentMin = 50m
			});
			await db.SaveChangesAsync();
		}
		finally
		{
			if (db != null)
			{
				await db.DisposeAsync();
			}
		}
		MonitoringDbContext db4 = Db();
		try
		{
			Assert.Equal(0, await new AlertEvaluationJob().RunAsync(db4, AsOf));
		}
		finally
		{
			if (db4 != null)
			{
				await db4.DisposeAsync();
			}
		}
		MonitoringDbContext db5 = Db();
		try
		{
			AlertRule rule2 = await db5.AlertRules.FirstAsync((AlertRule r) => r.RuleCode == "IIS_CONN_BASELINE");
			Assert.False(await db5.AlertEvents.AnyAsync((AlertEvent a) => a.RuleId == rule2.Id));
		}
		finally
		{
			if (db5 != null)
			{
				await db5.DisposeAsync();
			}
		}
		for (int i = 0; i < 4; i++)
		{
			MonitoringDbContext db3 = Db();
			try
			{
				await new AlertEvaluationJob().RunAsync(db3, AsOf);
			}
			finally
			{
				if (db3 != null)
				{
					await db3.DisposeAsync();
				}
			}
		}
		MonitoringDbContext db2 = Db();
		try
		{
			AlertRule rule = await db2.AlertRules.FirstAsync((AlertRule r) => r.RuleCode == "IIS_CONN_BASELINE");
			AlertEvent alert = await db2.AlertEvents.FirstOrDefaultAsync((AlertEvent a) => a.RuleId == rule.Id);
			Assert.NotNull(alert);
			Assert.Equal("Yellow", alert.AlertLevel);
			Assert.Contains("基线", alert.CurrentValue);
		}
		finally
		{
			if (db2 != null)
			{
				await db2.DisposeAsync();
			}
		}
	}

	[Fact]
	public async Task AlertEvaluation_StateMachine_DurationSilenceRecovery()
	{
		MonitoringDbContext db = Db();
		long dbId;
		try
		{
			await DbSeeder.EnsureCreatedAsync(db);
			await DbSeeder.SeedBaselineAsync(db);
			MonitoringEnvironment env = await db.Environments.FirstAsync();
			ContentDatabase cdb = new ContentDatabase
			{
				EnvironmentId = env.Id,
				DbName = "WSS_SM",
				Status = "Online"
			};
			db.ContentDatabases.Add(cdb);
			await db.SaveChangesAsync();
			// 本用例验证的是 CONTENT_DB_SIZE 的状态机（持续/静默/恢复），断言里用的是
			// "本轮新增了几条预警"这种全局计数。2026-09-23 新增 SQL_BACKUP_AGE 之后，
			// 这个新建的内容库同时也会被备份规则命中 → 计数从 1 变 2，用例被打断。
			// 只保留本用例关心的规则，避免"每加一条内置规则就打翻一个老用例"。
			foreach (AlertRule other in await db.AlertRules.Where(r => r.RuleCode != "CONTENT_DB_SIZE").ToListAsync())
			{
				other.Enabled = false;
			}
			await db.SaveChangesAsync();
			dbId = cdb.Id;
			db.ContentDbDailySnapshots.Add(new ContentDbDailySnapshot
			{
				SnapshotDate = AsOf.Date,
				ContentDatabaseId = dbId,
				DataSizeBytes = 225485783040L,
				RiskLevel = "Red"
			});
			await db.SaveChangesAsync();
		}
		finally
		{
			if (db != null)
			{
				await db.DisposeAsync();
			}
		}
		MonitoringDbContext db2 = Db();
		try
		{
			Assert.Equal(1, await new AlertEvaluationJob().RunAsync(db2, AsOf));
		}
		finally
		{
			if (db2 != null)
			{
				await db2.DisposeAsync();
			}
		}
		MonitoringDbContext db4 = Db();
		try
		{
			Assert.Equal(0, await new AlertEvaluationJob().RunAsync(db4, AsOf));
		}
		finally
		{
			if (db4 != null)
			{
				await db4.DisposeAsync();
			}
		}
		MonitoringDbContext db6 = Db();
		try
		{
			(await db6.ContentDbDailySnapshots.FirstAsync((ContentDbDailySnapshot s) => s.ContentDatabaseId == dbId)).DataSizeBytes = 107374182400L;
			await db6.SaveChangesAsync();
		}
		finally
		{
			if (db6 != null)
			{
				await db6.DisposeAsync();
			}
		}
		for (int i = 0; i < 3; i++)
		{
			MonitoringDbContext db5 = Db();
			try
			{
				await new AlertEvaluationJob().RunAsync(db5, AsOf);
			}
			finally
			{
				if (db5 != null)
				{
					await db5.DisposeAsync();
				}
			}
		}
		MonitoringDbContext db3 = Db();
		try
		{
			AlertRule rule = await db3.AlertRules.FirstAsync((AlertRule r) => r.RuleCode == "CONTENT_DB_SIZE");
			AlertEvent alert = await db3.AlertEvents.FirstAsync((AlertEvent a) => a.RuleId == rule.Id && a.ObjectId == (long?)dbId);
			Assert.Equal("Resolved", alert.Status);
			Assert.NotNull(alert.ResolvedAt);
		}
		finally
		{
			if (db3 != null)
			{
				await db3.DisposeAsync();
			}
		}
	}

	[Fact]
	public async Task AlertEvaluation_AgentOffline_RaisesAndResolves()
	{
		MonitoringDbContext db = Db();
		long offlineNodeId;
		long onlineNodeId;
		try
		{
			await DbSeeder.EnsureCreatedAsync(db);
			await DbSeeder.SeedBaselineAsync(db);
			MonitoringEnvironment env = await db.Environments.FirstAsync();
			ServerNode offline = new ServerNode
			{
				EnvironmentId = env.Id,
				ServerName = "WFE-DEAD",
				ServerRole = "WFE",
				AgentId = "WFE-DEAD",
				Status = "Online",
				LastHeartbeat = AsOf.AddMinutes(-20.0)
			};
			ServerNode online = new ServerNode
			{
				EnvironmentId = env.Id,
				ServerName = "WFE-LIVE",
				ServerRole = "WFE",
				AgentId = "WFE-LIVE",
				Status = "Online",
				LastHeartbeat = AsOf.AddMinutes(-1.0)
			};
			db.ServerNodes.AddRange(offline, online);
			await db.SaveChangesAsync();
			offlineNodeId = offline.Id;
			onlineNodeId = online.Id;
		}
		finally
		{
			if (db != null)
			{
				await db.DisposeAsync();
			}
		}
		MonitoringDbContext db4 = Db();
		try
		{
			await new AlertEvaluationJob().RunAsync(db4, AsOf);
		}
		finally
		{
			if (db4 != null)
			{
				await db4.DisposeAsync();
			}
		}
		MonitoringDbContext db5 = Db();
		try
		{
			AlertRule rule2 = await db5.AlertRules.FirstAsync((AlertRule r) => r.RuleCode == "AGENT_OFFLINE");
			AlertEvent alert = await db5.AlertEvents.FirstOrDefaultAsync((AlertEvent a) => a.RuleId == rule2.Id && a.ObjectId == (long?)offlineNodeId);
			Assert.NotNull(alert);
			Assert.Equal("Red", alert.AlertLevel);
			Assert.False(await db5.AlertEvents.AnyAsync((AlertEvent a) => a.RuleId == rule2.Id && a.ObjectId == (long?)onlineNodeId));
		}
		finally
		{
			if (db5 != null)
			{
				await db5.DisposeAsync();
			}
		}
		MonitoringDbContext db6 = Db();
		try
		{
			(await db6.ServerNodes.FirstAsync((ServerNode s) => s.Id == offlineNodeId)).LastHeartbeat = AsOf.AddMinutes(-1.0);
			await db6.SaveChangesAsync();
		}
		finally
		{
			if (db6 != null)
			{
				await db6.DisposeAsync();
			}
		}
		MonitoringDbContext db3 = Db();
		try
		{
			await new AlertEvaluationJob().RunAsync(db3, AsOf);
		}
		finally
		{
			if (db3 != null)
			{
				await db3.DisposeAsync();
			}
		}
		MonitoringDbContext db2 = Db();
		try
		{
			AlertRule rule = await db2.AlertRules.FirstAsync((AlertRule r) => r.RuleCode == "AGENT_OFFLINE");
			Assert.Equal("Resolved", (await db2.AlertEvents.FirstAsync((AlertEvent a) => a.RuleId == rule.Id && a.ObjectId == (long?)offlineNodeId)).Status);
		}
		finally
		{
			if (db2 != null)
			{
				await db2.DisposeAsync();
			}
		}
	}

	[Fact]
	public async Task AlertEvaluation_AgUnhealthy_RaisesAlert()
	{
		MonitoringDbContext db = Db();
		try
		{
			await DbSeeder.EnsureCreatedAsync(db);
			await DbSeeder.SeedBaselineAsync(db);
			db.SqlAgReplicas.AddRange(new SqlAgReplica
			{
				CollectTime = AsOf,
				SqlServerId = 1L,
				AgName = "AG1",
				ReplicaServer = "SQL01",
				DatabaseName = "WSS_Content_01",
				Role = "PRIMARY",
				SynchronizationState = "SYNCHRONIZED",
				SynchronizationHealth = "HEALTHY",
				SendQueueKb = 0L,
				RedoQueueKb = 0L
			}, new SqlAgReplica
			{
				CollectTime = AsOf,
				SqlServerId = 1L,
				AgName = "AG1",
				ReplicaServer = "SQL02",
				DatabaseName = "WSS_Content_01",
				Role = "SECONDARY",
				SynchronizationState = "NOT SYNCHRONIZING",
				SynchronizationHealth = "NOT_HEALTHY",
				SendQueueKb = 50000L,
				RedoQueueKb = 80000L
			});
			await db.SaveChangesAsync();
		}
		finally
		{
			if (db != null)
			{
				await db.DisposeAsync();
			}
		}
		MonitoringDbContext db2 = Db();
		try
		{
			Assert.True(await new AlertEvaluationJob().RunAsync(db2, AsOf) >= 1);
		}
		finally
		{
			if (db2 != null)
			{
				await db2.DisposeAsync();
			}
		}
		MonitoringDbContext db3 = Db();
		try
		{
			AlertRule rule = await db3.AlertRules.FirstAsync((AlertRule r) => r.RuleCode == "SQL_AG_UNHEALTHY");
			AlertEvent alert = await db3.AlertEvents.FirstOrDefaultAsync((AlertEvent a) => a.RuleId == rule.Id);
			Assert.NotNull(alert);
			Assert.Contains("不健康", alert.CurrentValue);
		}
		finally
		{
			if (db3 != null)
			{
				await db3.DisposeAsync();
			}
		}
	}

	[Fact]
	public async Task ContentDbForecast_ComputesDaysToRedThreshold()
	{
		MonitoringDbContext db = Db();
		long dbId;
		try
		{
			await DbSeeder.EnsureCreatedAsync(db);
			await DbSeeder.SeedBaselineAsync(db);
			MonitoringEnvironment env = await db.Environments.FirstAsync();
			ContentDatabase cdb = new ContentDatabase
			{
				EnvironmentId = env.Id,
				DbName = "WSS_Forecast",
				Status = "Online"
			};
			db.ContentDatabases.Add(cdb);
			await db.SaveChangesAsync();
			dbId = cdb.Id;
			for (int d = 0; d <= 30; d++)
			{
				db.ContentDbDailySnapshots.Add(new ContentDbDailySnapshot
				{
					SnapshotDate = AsOf.Date.AddDays(-30 + d),
					ContentDatabaseId = dbId,
					DataSizeBytes = (long)(130 + d) * 1073741824L,
					Growth30dBytes = 32212254720L,
					RiskLevel = "Normal"
				});
			}
			await db.SaveChangesAsync();
		}
		finally
		{
			if (db != null)
			{
				await db.DisposeAsync();
			}
		}
		MonitoringDbContext db2 = Db();
		try
		{
			await new ContentDbForecastJob().RunAsync(db2);
		}
		finally
		{
			if (db2 != null)
			{
				await db2.DisposeAsync();
			}
		}
		MonitoringDbContext db3 = Db();
		try
		{
			ContentDbDailySnapshot latest = await (from s in db3.ContentDbDailySnapshots
				where s.ContentDatabaseId == dbId
				orderby s.SnapshotDate descending
				select s).FirstAsync();
			Assert.NotNull(latest.DaysToRedThreshold);
			Assert.InRange(latest.DaysToRedThreshold.Value, 30, 50);
		}
		finally
		{
			if (db3 != null)
			{
				await db3.DisposeAsync();
			}
		}
	}

	[Fact]
	public async Task Rollup_5minToHourlyToDaily()
	{
		DateTime hour = new DateTime(2026, 6, 1, 9, 0, 0, DateTimeKind.Utc);
		MonitoringDbContext db = Db();
		try
		{
			await DbSeeder.EnsureCreatedAsync(db);
			for (int i = 0; i < 3; i++)
			{
				db.Request5minSummaries.Add(new Request5minSummary
				{
					BucketStart = hour.AddMinutes(i * 5),
					ServerId = 1L,
					SiteCollectionId = 7L,
					RequestType = "Page",
					RequestCount = 100L,
					Error5xxCount = 2L,
					AvgMs = 500 + i * 100,
					P95Ms = 1000 + i * 200,
					P99Ms = 2000,
					MaxMs = 3000,
					BytesSent = 10000L,
					UniqueUserCount = 20
				});
			}
			await db.SaveChangesAsync();
		}
		finally
		{
			if (db != null)
			{
				await db.DisposeAsync();
			}
		}
		MonitoringDbContext db2 = Db();
		try
		{
			var (hourly, daily) = await new RollupJob().RunAsync(db2, hour.AddHours(1.0));
			Assert.True(hourly >= 1);
			Assert.True(daily >= 1);
		}
		finally
		{
			if (db2 != null)
			{
				await db2.DisposeAsync();
			}
		}
		MonitoringDbContext db3 = Db();
		try
		{
			RequestHourlySummary h = await db3.RequestHourlySummaries.FirstAsync((RequestHourlySummary x) => x.SiteCollectionId == (long?)7L && x.RequestType == "Page");
			Assert.Equal(300L, h.RequestCount);
			Assert.Equal(1400, h.P95Ms);
			Assert.Equal(6L, h.Error5xxCount);
			Assert.Equal(300L, (await db3.RequestDailySummaries.FirstAsync((RequestDailySummary x) => x.SiteCollectionId == (long?)7L)).RequestCount);
		}
		finally
		{
			if (db3 != null)
			{
				await db3.DisposeAsync();
			}
		}
	}

	[Fact]
	public async Task Backfill_ReaggregatesDirtyWindow()
	{
		DateTime bucket = new DateTime(2026, 6, 1, 9, 0, 0, DateTimeKind.Utc);
		MonitoringDbContext db = Db();
		try
		{
			await DbSeeder.EnsureCreatedAsync(db);
			new SiteCollection
			{
				EnvironmentId = 1L,
				Url = "https://x/sites/f",
				Path = "/sites/f"
			};
			db.Environments.Add(new MonitoringEnvironment
			{
				Name = "P",
				Code = "P"
			});
			await db.SaveChangesAsync();
			db.IisRequestRaws.Add(new IisRequestRaw
			{
				ServerId = 1L,
				RequestTime = bucket.AddMinutes(1.0),
				UriStem = "/late.aspx",
				StatusCode = 200,
				TimeTakenMs = 120,
				BytesSent = 500L,
				RequestType = "Page",
				SiteCollectionId = 7L,
				Username = "u",
				LineKey = "late-1"
			});
			db.DirtyAggregationWindows.Add(new DirtyAggregationWindow
			{
				BucketStart = bucket,
				MarkedAt = bucket.AddMinutes(2.0),
				Processed = false
			});
			await db.SaveChangesAsync();
		}
		finally
		{
			if (db != null)
			{
				await db.DisposeAsync();
			}
		}
		MonitoringDbContext db2 = Db();
		try
		{
			await new BackfillAggregationJob().RunAsync(db2, bucket.AddMinutes(20.0));
		}
		finally
		{
			if (db2 != null)
			{
				await db2.DisposeAsync();
			}
		}
		MonitoringDbContext db3 = Db();
		try
		{
			Assert.True(await db3.Request5minSummaries.AnyAsync((Request5minSummary s) => s.BucketStart == bucket && s.SiteCollectionId == (long?)7L));
			Assert.True(await db3.DirtyAggregationWindows.Where((DirtyAggregationWindow d) => d.BucketStart == bucket).AllAsync((DirtyAggregationWindow d) => d.Processed));
		}
		finally
		{
			if (db3 != null)
			{
				await db3.DisposeAsync();
			}
		}
	}

	[Fact]
	public async Task AlertEvaluation_RaisesAlertsFromMetrics()
	{
		MonitoringDbContext db = Db();
		try
		{
			await DbSeeder.EnsureCreatedAsync(db);
			await DbSeeder.SeedBaselineAsync(db);
			await DbSeeder.SeedDemoAsync(db, AsOf);
			db.AlertEvents.RemoveRange(db.AlertEvents);
			await db.SaveChangesAsync();
		}
		finally
		{
			if (db != null)
			{
				await db.DisposeAsync();
			}
		}
		MonitoringDbContext db2 = Db();
		try
		{
			Assert.True(await new AlertEvaluationJob().RunAsync(db2, AsOf) >= 1);
		}
		finally
		{
			if (db2 != null)
			{
				await db2.DisposeAsync();
			}
		}
		MonitoringDbContext db3 = Db();
		try
		{
			Assert.True(await db3.AlertEvents.AnyAsync((AlertEvent a) => a.ObjectType == "DB" && a.AlertLevel == "Red"));
			Assert.True(await db3.AlertEvents.AnyAsync((AlertEvent a) => a.ObjectType == "Site"));
		}
		finally
		{
			if (db3 != null)
			{
				await db3.DisposeAsync();
			}
		}
	}

	public void Dispose()
	{
		TestSqlServer.DropDatabase(_dbName);
	}
	[Fact]
	public async Task AlertEvaluation_SqlBlockingDuration_RaisesAndResolves()
	{
		// 触发：最近 5 分钟内存在被阻塞会话（SQL_BLOCKING_DURATION Yellow=0）
		MonitoringDbContext db = Db();
		long? cdbId;
		try
		{
			await DbSeeder.EnsureCreatedAsync(db);
			await DbSeeder.SeedBaselineAsync(db);
			MonitoringEnvironment env = await db.Environments.FirstAsync();
			ContentDatabase cdb = new ContentDatabase
			{
				EnvironmentId = env.Id,
				DbName = "SP_CONTENT",
				Status = "Online"
			};
			db.ContentDatabases.Add(cdb);
			await db.SaveChangesAsync();
			cdbId = cdb.Id;
			db.SqlRequests.Add(new SqlRequest1min
			{
				CollectTime = AsOf.AddMinutes(-1.0),
				SqlServerId = 14,
				DatabaseName = "SP_CONTENT",
				BlockedSessions = 5
			});
			await db.SaveChangesAsync();
		}
		finally
		{
			if (db != null)
			{
				await db.DisposeAsync();
			}
		}
		MonitoringDbContext db2 = Db();
		try
		{
			// DurationMinutes=5：连续 5 个评估周期才正式触发
			for (int i = 0; i < 5; i++)
			{
				await new AlertEvaluationJob().RunAsync(db2, AsOf);
			}
			AlertRule rule = await db2.AlertRules.FirstAsync((AlertRule r) => r.RuleCode == "SQL_BLOCKING_DURATION");
			AlertEvent alert = await db2.AlertEvents.FirstAsync((AlertEvent a) => a.RuleId == rule.Id && a.ObjectId == cdbId);
			Assert.Equal("Yellow", alert.AlertLevel);
			Assert.Equal("Open", alert.Status);
		}
		finally
		{
			if (db2 != null)
			{
				await db2.DisposeAsync();
			}
		}
		MonitoringDbContext db3 = Db();
		try
		{
			// 修复：删除阻塞会话数据 → 事件恢复
			db3.SqlRequests.RemoveRange(db3.SqlRequests.Where(r => r.DatabaseName == "SP_CONTENT"));
			await db3.SaveChangesAsync();
		}
		finally
		{
			if (db3 != null)
			{
				await db3.DisposeAsync();
			}
		}
		MonitoringDbContext db4 = Db();
		try
		{
			// RecoveryPeriods=3：连续 3 个正常周期才恢复
			for (int i = 0; i < 3; i++)
			{
				await new AlertEvaluationJob().RunAsync(db4, AsOf);
			}
			AlertRule rule = await db4.AlertRules.FirstAsync((AlertRule r) => r.RuleCode == "SQL_BLOCKING_DURATION");
			Assert.Equal("Resolved", (await db4.AlertEvents.FirstAsync((AlertEvent a) => a.RuleId == rule.Id && a.ObjectId == cdbId)).Status);
		}
		finally
		{
			if (db4 != null)
			{
				await db4.DisposeAsync();
			}
		}
	}

	[Fact]
	public async Task AlertEvaluation_SqlFileIoLatency_RaisesAndResolves()
	{
		// 触发：最新 ROWS 样本读延迟 > 50ms（Red）、LOG 写延迟 > 50ms（Red）
		MonitoringDbContext db = Db();
		long? cdbId;
		try
		{
			await DbSeeder.EnsureCreatedAsync(db);
			await DbSeeder.SeedBaselineAsync(db);
			MonitoringEnvironment env = await db.Environments.FirstAsync();
			ContentDatabase cdb = new ContentDatabase
			{
				EnvironmentId = env.Id,
				DbName = "SP_IO",
				Status = "Online"
			};
			db.ContentDatabases.Add(cdb);
			await db.SaveChangesAsync();
			cdbId = cdb.Id;
			db.SqlFileIos.Add(new SqlFileIo1min
			{
				CollectTime = AsOf.AddMinutes(-1.0),
				SqlServerId = 14,
				DatabaseName = "SP_IO",
				FileType = "ROWS",
				ReadLatencyMs = 88.5m,
				WriteLatencyMs = 2.0m
			});
			db.SqlFileIos.Add(new SqlFileIo1min
			{
				CollectTime = AsOf.AddMinutes(-1.0),
				SqlServerId = 14,
				DatabaseName = "SP_IO",
				FileType = "LOG",
				ReadLatencyMs = 1.0m,
				WriteLatencyMs = 93.2m
			});
			await db.SaveChangesAsync();
		}
		finally
		{
			if (db != null)
			{
				await db.DisposeAsync();
			}
		}
		MonitoringDbContext db2 = Db();
		try
		{
			for (int i = 0; i < 5; i++)
			{
				await new AlertEvaluationJob().RunAsync(db2, AsOf);
			}
			AlertRule readRule = await db2.AlertRules.FirstAsync((AlertRule r) => r.RuleCode == "SQL_DATA_READ_LATENCY");
			AlertEvent readAlert = await db2.AlertEvents.FirstAsync((AlertEvent a) => a.RuleId == readRule.Id && a.ObjectId == cdbId);
			Assert.Equal("Red", readAlert.AlertLevel);
			AlertRule writeRule = await db2.AlertRules.FirstAsync((AlertRule r) => r.RuleCode == "SQL_LOG_WRITE_LATENCY");
			AlertEvent writeAlert = await db2.AlertEvents.FirstAsync((AlertEvent a) => a.RuleId == writeRule.Id && a.ObjectId == cdbId);
			Assert.Equal("Red", writeAlert.AlertLevel);
		}
		finally
		{
			if (db2 != null)
			{
				await db2.DisposeAsync();
			}
		}
		MonitoringDbContext dbDel = Db();
		try
		{
			dbDel.SqlFileIos.RemoveRange(dbDel.SqlFileIos.Where(f => f.DatabaseName == "SP_IO"));
			await dbDel.SaveChangesAsync();
		}
		finally
		{
			if (dbDel != null)
			{
				await dbDel.DisposeAsync();
			}
		}
		MonitoringDbContext db3 = Db();
		try
		{
			for (int i = 0; i < 3; i++)
			{
				await new AlertEvaluationJob().RunAsync(db3, AsOf);
			}
			AlertRule readRule = await db3.AlertRules.FirstAsync((AlertRule r) => r.RuleCode == "SQL_DATA_READ_LATENCY");
			Assert.Equal("Resolved", (await db3.AlertEvents.FirstAsync((AlertEvent a) => a.RuleId == readRule.Id && a.ObjectId == cdbId)).Status);
		}
		finally
		{
			if (db3 != null)
			{
				await db3.DisposeAsync();
			}
		}
	}

	[Fact]
	public async Task AlertEvaluation_SqlLogUsage_RaisesAndResolves()
	{
		// 触发：日志使用率 > 85%（Red）
		MonitoringDbContext db = Db();
		long? cdbId;
		try
		{
			await DbSeeder.EnsureCreatedAsync(db);
			await DbSeeder.SeedBaselineAsync(db);
			MonitoringEnvironment env = await db.Environments.FirstAsync();
			ContentDatabase cdb = new ContentDatabase
			{
				EnvironmentId = env.Id,
				DbName = "SP_LOG",
				Status = "Online"
			};
			db.ContentDatabases.Add(cdb);
			await db.SaveChangesAsync();
			cdbId = cdb.Id;
			db.SqlDatabaseLogs.Add(new SqlDatabaseLog1min
			{
				CollectTime = AsOf.AddMinutes(-1.0),
				SqlServerId = 14,
				DatabaseName = "SP_LOG",
				LogSizeBytes = 1024L * 1024 * 1024,
				LogUsedBytes = 950L * 1024 * 1024,
				LogUsedPercent = 92.8m
			});
			await db.SaveChangesAsync();
		}
		finally
		{
			if (db != null)
			{
				await db.DisposeAsync();
			}
		}
		MonitoringDbContext db2 = Db();
		try
		{
			for (int i = 0; i < 5; i++)
			{
				await new AlertEvaluationJob().RunAsync(db2, AsOf);
			}
			AlertRule rule = await db2.AlertRules.FirstAsync((AlertRule r) => r.RuleCode == "SQL_LOG_USAGE");
			AlertEvent alert = await db2.AlertEvents.FirstAsync((AlertEvent a) => a.RuleId == rule.Id && a.ObjectId == cdbId);
			Assert.Equal("Red", alert.AlertLevel);
			Assert.Equal("Open", alert.Status);
		}
		finally
		{
			if (db2 != null)
			{
				await db2.DisposeAsync();
			}
		}
		MonitoringDbContext db3 = Db();
		try
		{
			db3.SqlDatabaseLogs.RemoveRange(db3.SqlDatabaseLogs.Where(l => l.DatabaseName == "SP_LOG"));
			await db3.SaveChangesAsync();
		}
		finally
		{
			if (db3 != null)
			{
				await db3.DisposeAsync();
			}
		}
		MonitoringDbContext db4 = Db();
		try
		{
			for (int i = 0; i < 3; i++)
			{
				await new AlertEvaluationJob().RunAsync(db4, AsOf);
			}
			AlertRule rule = await db4.AlertRules.FirstAsync((AlertRule r) => r.RuleCode == "SQL_LOG_USAGE");
			Assert.Equal("Resolved", (await db4.AlertEvents.FirstAsync((AlertEvent a) => a.RuleId == rule.Id && a.ObjectId == cdbId)).Status);
		}
		finally
		{
			if (db4 != null)
			{
				await db4.DisposeAsync();
			}
		}
	}

	[Fact]
	public async Task AlertEvaluation_Http503_UnmappedSite_Raises()
	{
		// 监控盲区回归（2026-08-07 金丝雀实测）：site_collection_id 为 NULL 的流量
		// 必须按"(未映射站点)"组评估，否则 503/5xx 预警被站点过滤静默吞掉。
		MonitoringDbContext db = Db();
		try
		{
			await DbSeeder.EnsureCreatedAsync(db);
			await DbSeeder.SeedBaselineAsync(db);
			DateTime bucket = new DateTime(AsOf.Ticks - AsOf.Ticks % TimeSpan.FromMinutes(5).Ticks, DateTimeKind.Utc);
			db.Request5minSummaries.Add(new Request5minSummary
			{
				BucketStart = bucket,
				EnvironmentId = 1,
				ServerId = 22,
				WebApplicationId = null,
				SiteCollectionId = null,
				RequestType = "Page",
				RequestCount = 120,
				Error4xxCount = 0,
				Error5xxCount = 120,
				Status503Count = 120,
				AvgMs = 2500,
				P95Ms = 2500
			});
			await db.SaveChangesAsync();
		}
		finally
		{
			if (db != null)
			{
				await db.DisposeAsync();
			}
		}
		MonitoringDbContext db2 = Db();
		try
		{
			for (int i = 0; i < 5; i++)
			{
				await new AlertEvaluationJob().RunAsync(db2, AsOf);
			}
			AlertRule rule = await db2.AlertRules.FirstAsync((AlertRule r) => r.RuleCode == "HTTP_503");
			AlertEvent alert = await db2.AlertEvents.FirstAsync((AlertEvent a) => a.RuleId == rule.Id);
			Assert.Equal("Red", alert.AlertLevel);
			Assert.Equal("Open", alert.Status);
			Assert.Equal("(未映射站点)", alert.ObjectName);
		}
		finally
		{
			if (db2 != null)
			{
				await db2.DisposeAsync();
			}
		}
	}

	[Fact]
	public async Task AlertEvaluation_TwoNullObjectIds_NoUniqueIndexCrash()
	{
		// 回归（2026-08-07）：同一轮两个 ObjectId 为 NULL 的对象（未映射 content DB 的站点）
		// 共享唯一索引键 (rule,type,NULL)，旧代码双双插入触发 ix_alert_runtime_state_rule_object
		// 冲突导致整轮评估失败、预警全停；修复后只评估首个、其余跳过。
		MonitoringDbContext db = Db();
		try
		{
			await DbSeeder.EnsureCreatedAsync(db);
			await DbSeeder.SeedBaselineAsync(db);
			MonitoringEnvironment env = await db.Environments.FirstAsync();
			// 两个站点，ContentDatabaseId 均为 NULL（未映射）
			SiteCollection s1 = new SiteCollection { Url = "https://null1/site", Host = "null1", Path = "/site", EnvironmentId = env.Id };
			SiteCollection s2 = new SiteCollection { Url = "https://null2/site", Host = "null2", Path = "/site", EnvironmentId = env.Id };
			db.SiteCollections.AddRange(s1, s2);
			await db.SaveChangesAsync();
			db.SiteDailySnapshots.AddRange(
				new SiteDailySnapshot { SnapshotDate = AsOf.Date, SiteCollectionId = s1.Id, ContentDatabaseId = null, StorageBytes = 300L * 1024 * 1024 * 1024 },
				new SiteDailySnapshot { SnapshotDate = AsOf.Date, SiteCollectionId = s2.Id, ContentDatabaseId = null, StorageBytes = 300L * 1024 * 1024 * 1024 });
			await db.SaveChangesAsync();
		}
		finally
		{
			if (db != null)
			{
				await db.DisposeAsync();
			}
		}
		MonitoringDbContext db2 = Db();
		try
		{
			for (int i = 0; i < 3; i++)
			{
				await new AlertEvaluationJob().RunAsync(db2, AsOf);
			}
			AlertRule rule = await db2.AlertRules.FirstAsync((AlertRule r) => r.RuleCode == "SITE_SIZE");
			int events = await db2.AlertEvents.CountAsync((AlertEvent a) => a.RuleId == rule.Id);
			// 不崩溃且产生预警（合并为一条或按对象两条均可接受；核心是评估不再整轮失败）
			Assert.True(events >= 1, "SITE_SIZE 预警应产生（未映射站点组）");
		}
		finally
		{
			if (db2 != null)
			{
				await db2.DisposeAsync();
			}
		}
	}

	/// <summary>
	/// 现场缺口（2026-09-23）：内置规则里**一条备份规则都没有**。实测内容库 WSS_Content 处于
	/// FULL 恢复模型、从来没有过完整备份（连 BACKUP LOG 都被 SQL 拒绝），事务日志涨到 94% 才被
	/// SQL_LOG_USAGE 发现。备份是最后一层防线，必须独立成规则：没备份=红，补上备份后自动解除。
	/// </summary>
	[Fact]
	public async Task AlertEvaluation_BackupAge_RaisesForNeverBackedUp_AndResolves()
	{
		MonitoringDbContext db = Db();
		try
		{
			await DbSeeder.EnsureCreatedAsync(db);
			await DbSeeder.SeedBaselineAsync(db);
			MonitoringEnvironment env = await db.Environments.FirstAsync();
			db.ContentDatabases.Add(new ContentDatabase { EnvironmentId = env.Id, DbName = "WSS_Content_BKPTEST" });
			await db.SaveChangesAsync();
		}
		finally
		{
			if (db != null)
			{
				await db.DisposeAsync();
			}
		}

		// 1) 从来没做过完整备份 → 直接红，且文案说明"从未"
		MonitoringDbContext db2 = Db();
		try
		{
			await new AlertEvaluationJob().RunAsync(db2, AsOf);
		}
		finally
		{
			if (db2 != null)
			{
				await db2.DisposeAsync();
			}
		}
		MonitoringDbContext db3 = Db();
		try
		{
			AlertRule rule = await db3.AlertRules.FirstAsync(r => r.RuleCode == "SQL_BACKUP_AGE");
			AlertEvent alert = await db3.AlertEvents.FirstOrDefaultAsync(a => a.RuleId == rule.Id && a.ObjectName == "WSS_Content_BKPTEST");
			Assert.NotNull(alert);
			Assert.Equal("Red", alert.AlertLevel);
			Assert.Contains("从未", alert.CurrentValue ?? string.Empty);
		}
		finally
		{
			if (db3 != null)
			{
				await db3.DisposeAsync();
			}
		}

		// 2) 补上 1 小时前的完整备份 → 连续 3 个评估周期后自动解除
		MonitoringDbContext db4 = Db();
		try
		{
			db4.SqlBackupHistories.Add(new SqlBackupHistory
			{
				DatabaseName = "WSS_Content_BKPTEST",
				Type = "D",
				BackupStart = AsOf.AddHours(-1.0),
				BackupFinish = AsOf.AddHours(-1.0),
				BackupSize = 1024
			});
			await db4.SaveChangesAsync();
		}
		finally
		{
			if (db4 != null)
			{
				await db4.DisposeAsync();
			}
		}
		for (int i = 0; i < 3; i++)
		{
			MonitoringDbContext dbi = Db();
			try
			{
				await new AlertEvaluationJob().RunAsync(dbi, AsOf);
			}
			finally
			{
				if (dbi != null)
				{
					await dbi.DisposeAsync();
				}
			}
		}
		MonitoringDbContext db5 = Db();
		try
		{
			AlertRule rule = await db5.AlertRules.FirstAsync(r => r.RuleCode == "SQL_BACKUP_AGE");
			AlertEvent alert = await db5.AlertEvents.FirstAsync(a => a.RuleId == rule.Id && a.ObjectName == "WSS_Content_BKPTEST");
			Assert.Equal("Resolved", alert.Status);
		}
		finally
		{
			if (db5 != null)
			{
				await db5.DisposeAsync();
			}
		}
	}
}
