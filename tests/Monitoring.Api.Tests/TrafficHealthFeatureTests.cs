using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Monitoring.Api.Contracts;
using Monitoring.Api.Controllers;
using Monitoring.Api.Services;
using Monitoring.Infrastructure;
using Monitoring.Infrastructure.Entities;
using Monitoring.Worker.Jobs;
using Xunit;

namespace Monitoring.Api.Tests;

public sealed class TrafficHealthFeatureTests : IDisposable
{
	private readonly string _dbName;

	private readonly DbContextOptions<MonitoringDbContext> _options;

	public TrafficHealthFeatureTests()
	{
		_dbName = $"SPM_Test_{Guid.NewGuid():N}";
		TestSqlServer.CreateDatabase(_dbName);
		_options = new DbContextOptionsBuilder<MonitoringDbContext>().UseSqlServer(TestSqlServer.ConnectionString(_dbName)).UseSnakeCaseNamingConvention().Options;
	}

	[Fact]
	public async Task UserActivityIngest_AccumulatesFragments_ButDuplicateBatchIsIdempotent()
	{
		MonitoringDbContext db2 = new MonitoringDbContext(_options);
		try
		{
			await db2.Database.EnsureCreatedAsync();
		}
		finally
		{
			if (db2 != null)
			{
				await db2.DisposeAsync();
			}
		}
		DateTime bucket = new DateTime(2026, 8, 6, 10, 0, 0, DateTimeKind.Utc);
		MonitoringDbContext db5 = new MonitoringDbContext(_options);
		try
		{
			Assert.False((await new IngestService(db5).IngestAsync(Batch("activity-1", 4))).Duplicate);
		}
		finally
		{
			if (db5 != null)
			{
				await db5.DisposeAsync();
			}
		}
		MonitoringDbContext db4 = new MonitoringDbContext(_options);
		try
		{
			Assert.False((await new IngestService(db4).IngestAsync(Batch("activity-2", 6))).Duplicate);
		}
		finally
		{
			if (db4 != null)
			{
				await db4.DisposeAsync();
			}
		}
		MonitoringDbContext db3 = new MonitoringDbContext(_options);
		try
		{
			Assert.True((await new IngestService(db3).IngestAsync(Batch("activity-2", 6))).Duplicate);
		}
		finally
		{
			if (db3 != null)
			{
				await db3.DisposeAsync();
			}
		}
		MonitoringDbContext db = new MonitoringDbContext(_options);
		try
		{
			IisUserActivity5min row = Assert.Single(await db.IisUserActivities.ToListAsync());
			Assert.Equal(10L, row.RequestCount);
			Assert.Equal(2L, row.FailureCount);
			Assert.Equal(4, row.DistinctUriCount);
		}
		finally
		{
			if (db != null)
			{
				await db.DisposeAsync();
			}
		}
		IngestBatchRequest Batch(string id, int count)
		{
			int num = 1;
			List<IngestItem> list = new List<IngestItem>(num);
			CollectionsMarshal.SetCount(list, num);
			Span<IngestItem> span = CollectionsMarshal.AsSpan(list);
			int index = 0;
			span[index] = new IngestItem("iis_user_5min", JsonSerializer.SerializeToElement(new
			{
				bucketStart = bucket,
				serverId = 9,
				siteCollectionId = 7L,
				username = "domain\\alice",
				clientIp = "192.0.2.22",
				clientFamily = "Browser",
				clientConfidence = "High",
				actionGroup = "Page",
				requestCount = count,
				successCount = count - 1,
				failureCount = 1,
				error4xxCount = 1,
				error5xxCount = 0,
				distinctUriCount = 2,
				firstSeenUtc = bucket,
				lastSeenUtc = bucket.AddMinutes(1.0)
			}));
			return new IngestBatchRequest(id, "WFE01", list);
		}
	}

	[Fact]
	public async Task TrafficAndHealthControllers_ReturnDemoResults()
	{
		MonitoringDbContext db = new MonitoringDbContext(_options);
		try
		{
			await DbSeeder.EnsureCreatedAsync(db);
			await DbSeeder.SeedBaselineAsync(db);
			await DbSeeder.SeedDemoAsync(db, DateTime.UtcNow);
		}
		finally
		{
			if (db != null)
			{
				await db.DisposeAsync();
			}
		}
		MonitoringDbContext db2 = new MonitoringDbContext(_options);
		try
		{
			OkObjectResult trafficResult = Assert.IsType<OkObjectResult>(await new TrafficController(db2).TopUsers());
			using JsonDocument trafficJson = JsonSerializer.SerializeToDocument(trafficResult.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));
			Assert.True(trafficJson.RootElement.GetProperty("items").GetArrayLength() >= 3);
			Assert.Contains(trafficJson.RootElement.GetProperty("items").EnumerateArray(), (JsonElement x) => x.GetProperty("username").GetString() == "domain\\migration.user");
			OkObjectResult healthResult = Assert.IsType<OkObjectResult>(await new ServerHealthController(db2).Errors());
			using JsonDocument healthJson = JsonSerializer.SerializeToDocument(healthResult.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));
			Assert.True(healthJson.RootElement.GetProperty("items").GetArrayLength() >= 3);
			Assert.True(healthJson.RootElement.GetProperty("summary").GetProperty("iis5xx").GetInt64() > 0);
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
	public async Task HealthErrors_ExcludeMonitorableByDefault_AndCanIncludeItExplicitly()
	{
		MonitoringDbContext db = new MonitoringDbContext(_options);
		try
		{
			await db.Database.EnsureCreatedAsync();
			await DbSeeder.SeedBaselineAsync(db);
			db.UlsLogRaws.AddRange(
				new UlsLogRaw
				{
					ServerId = 1, Timestamp = DateTime.UtcNow.AddMinutes(-1),
					Product = "SharePoint Foundation", Category = "Health",
					Level = "Monitorable", Message = "运行信息", CorrelationId = "m1",
					OccurrenceCount = 10, LineKey = $"monitorable-{Guid.NewGuid():N}"
				},
				new UlsLogRaw
				{
					ServerId = 1, Timestamp = DateTime.UtcNow,
					Product = "SharePoint Foundation", Category = "Runtime",
					Level = "Unexpected", Message = "真实异常", CorrelationId = "u1",
					OccurrenceCount = 2, LineKey = $"unexpected-{Guid.NewGuid():N}"
				});
			await db.SaveChangesAsync();
		}
		finally
		{
			await db.DisposeAsync();
		}

		MonitoringDbContext assertionDb = new MonitoringDbContext(_options);
		try
		{
			var issues = Assert.IsType<OkObjectResult>(await new ServerHealthController(assertionDb).Errors(source: "uls"));
			using var issuesJson = JsonSerializer.SerializeToDocument(issues.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));
			Assert.Equal(2, issuesJson.RootElement.GetProperty("summary").GetProperty("ulsOccurrences").GetInt64());
			Assert.DoesNotContain(issuesJson.RootElement.GetProperty("items").EnumerateArray(),
				x => x.GetProperty("severity").GetString() == "Info");

			var all = Assert.IsType<OkObjectResult>(await new ServerHealthController(assertionDb)
				.Errors(source: "uls", includeMonitorable: true));
			using var allJson = JsonSerializer.SerializeToDocument(all.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));
			Assert.Equal(12, allJson.RootElement.GetProperty("summary").GetProperty("ulsOccurrences").GetInt64());
			Assert.Contains(allJson.RootElement.GetProperty("items").EnumerateArray(),
				x => x.GetProperty("severity").GetString() == "Info");
		}
		finally
		{
			await assertionDb.DisposeAsync();
		}
	}

	[Fact]
	public async Task AlertJob_RaisesWebDavBulkAlert()
	{
		MonitoringDbContext db = new MonitoringDbContext(_options);
		try
		{
			await DbSeeder.EnsureCreatedAsync(db);
			await DbSeeder.SeedBaselineAsync(db);
			db.IisUserActivities.Add(new IisUserActivity5min
			{
				GroupKey = Guid.NewGuid().ToString("N"),
				BucketStart = DateTime.UtcNow.AddMinutes(-2.0),
				ServerId = 1L,
				Username = "domain\\bulk.user",
				ClientIp = "192.0.2.23",
				ClientFamily = "WindowsWebDav",
				ClientConfidence = "High",
				ActionGroup = "WebDavRead",
				IsWebDav = true,
				RequestCount = 1200L,
				SuccessCount = 1200L,
				WebDavOperationCount = 1200L,
				DistinctUriCount = 800,
				FirstSeenUtc = DateTime.UtcNow.AddMinutes(-2.0),
				LastSeenUtc = DateTime.UtcNow
			});
			await db.SaveChangesAsync();
			await new AlertEvaluationJob().RunAsync(db, DateTime.UtcNow);
			Assert.Contains(await db.AlertEvents.ToListAsync(), (AlertEvent x) => x.ObjectType == "UserActivity" && x.AlertLevel == "Red");
		}
		finally
		{
			if (db != null)
			{
				await db.DisposeAsync();
			}
		}
	}

	public void Dispose()
	{
		TestSqlServer.DropDatabase(_dbName);
	}
}

