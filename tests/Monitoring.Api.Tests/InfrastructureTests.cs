using Microsoft.EntityFrameworkCore;
using Monitoring.Infrastructure;

namespace Monitoring.Api.Tests;

/// <summary>
/// Infrastructure 集成测试：用真实 SQL Server 测试库（用户决定：不用 SQLite）验证
/// EF 实体映射、snake_case 列名、索引与种子数据，并验证演示数据经评分引擎产生预期评分（finance 高优先级拆分）。
/// </summary>
public class InfrastructureTests : IDisposable
{
    private readonly string _dbName;
    private readonly DbContextOptions<MonitoringDbContext> _options;

    public InfrastructureTests()
    {
        _dbName = $"SPM_Test_{Guid.NewGuid():N}";
        TestSqlServer.CreateDatabase(_dbName);
        _options = new DbContextOptionsBuilder<MonitoringDbContext>()
            .UseSqlServer(TestSqlServer.ConnectionString(_dbName))
            .UseSnakeCaseNamingConvention()
            .Options;
    }

    public void Dispose() => TestSqlServer.DropDatabase(_dbName);

    private MonitoringDbContext NewContext() => new(_options);

    [Fact]
    public async Task Seed_CreatesSchemaAndData()
    {
        var asOf = new DateTime(2026, 5, 31, 12, 0, 0, DateTimeKind.Utc);

        await using (var db = NewContext())
        {
            await DbSeeder.EnsureCreatedAsync(db);
            await DbSeeder.SeedBaselineAsync(db);
            await DbSeeder.SeedDemoAsync(db, asOf);
        }

        await using (var db = NewContext())
        {
            Assert.Equal(1, await db.Environments.CountAsync());
            Assert.True(await db.AlertRules.CountAsync() >= 18);
            Assert.Equal(3, await db.SiteCollections.CountAsync());
            Assert.Equal(2, await db.ContentDatabases.CountAsync());
            Assert.Equal(5, await db.ServerNodes.CountAsync());
            // 种子现在含风险评分历史(今天 3 站 + 29 天历史)，断言"3 个不同站点有评分"而非固定总行数（历史无关）
        Assert.Equal(3, await db.SiteRiskScores.Select(x => x.SiteCollectionId).Distinct().CountAsync());
            Assert.True(await db.Request5minSummaries.AnyAsync());
            Assert.True(await db.AlertEvents.CountAsync() >= 3);
            Assert.Equal(3, await db.ArchiveItems.CountAsync());
            Assert.Equal(1, await db.ArchiveItems.CountAsync(x => x.Status == "Archived"));
        }
    }

    [Fact]
    public async Task Seed_FinanceScore_IsHighPrioritySplit()
    {
        var asOf = new DateTime(2026, 5, 31, 12, 0, 0, DateTimeKind.Utc);
        await using (var db = NewContext())
        {
            await DbSeeder.EnsureCreatedAsync(db);
            await DbSeeder.SeedBaselineAsync(db);
            await DbSeeder.SeedDemoAsync(db, asOf);
        }

        await using (var db = NewContext())
        {
            var finance = await db.SiteCollections.FirstAsync(s => s.Path == "/sites/finance");
            var score = await db.SiteRiskScores.FirstAsync(s => s.SiteCollectionId == finance.Id);
            Assert.True(score.TotalScore > 85, $"finance 总分应 > 85，实际 {score.TotalScore}");
            Assert.Equal("高优先级拆分", score.Recommendation);

            var projectA = await db.SiteCollections.FirstAsync(s => s.Path == "/sites/projectA");
            var pScore = await db.SiteRiskScores.FirstAsync(s => s.SiteCollectionId == projectA.Id);
            Assert.Equal("规划独立 Content DB", pScore.Recommendation);

            var archive = await db.SiteCollections.FirstAsync(s => s.Path == "/sites/archive");
            var aScore = await db.SiteRiskScores.FirstAsync(s => s.SiteCollectionId == archive.Id);
            Assert.Equal("优先归档冷数据", aScore.Recommendation);
        }
    }

    [Fact]
    public async Task Seed_IsIdempotent()
    {
        var asOf = new DateTime(2026, 5, 31, 12, 0, 0, DateTimeKind.Utc);
        await using var db = NewContext();
        await DbSeeder.EnsureCreatedAsync(db);
        await DbSeeder.SeedBaselineAsync(db);
        await DbSeeder.SeedDemoAsync(db, asOf);
        await DbSeeder.SeedBaselineAsync(db);
        await DbSeeder.SeedDemoAsync(db, asOf); // 第二次不应重复插入

        Assert.Equal(3, await db.SiteCollections.CountAsync());
    }
}
