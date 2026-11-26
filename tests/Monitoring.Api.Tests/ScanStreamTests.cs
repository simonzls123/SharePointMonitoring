using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Archive.Core.SharePoint;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Monitoring.Infrastructure;
using Monitoring.Infrastructure.Entities;
using Monitoring.Worker.Jobs;
using Xunit;

namespace Monitoring.Api.Tests;

/// <summary>
/// PRD V1.1 R7 边扫描边归档 + 全量/增量水位扫描测试（worker 侧 ArchiveCandidateScanJob）：
///  - 免审批策略：扫描即入队（archive_item=ArchivePending + archive_job=ArchivePending，site_url 冗余、url_hash 幂等键）；
///  - 增量水位：整轮成功后推进 watermark，二次扫描只入队新增/变更文件；
///  - 需审批策略：仍建 Candidate（不建 job），兼容现有审批流。
/// </summary>
public class ScanStreamTests : IDisposable
{
    private readonly string _dbName;
    private readonly DbContextOptions<MonitoringDbContext> _options;
    private readonly string _spRoot;
    private static readonly DateTime AsOf = new DateTime(2026, 5, 31, 12, 0, 0, DateTimeKind.Utc);

    public ScanStreamTests()
    {
        _dbName = $"SPM_Test_{Guid.NewGuid():N}";
        TestSqlServer.CreateDatabase(_dbName);
        _options = new DbContextOptionsBuilder<MonitoringDbContext>()
            .UseSqlServer(TestSqlServer.ConnectionString(_dbName)).UseSnakeCaseNamingConvention().Options;
        _spRoot = Path.Combine(Path.GetTempPath(), $"scanstream_{Guid.NewGuid():N}");
    }

    private MonitoringDbContext Db() => new MonitoringDbContext(_options);

    private async Task SeedAsync()
    {
        await using var db = Db();
        await DbSeeder.EnsureCreatedAsync(db);
        await DbSeeder.SeedBaselineAsync(db);
    }

    /// <summary>在模拟 SharePoint 内容目录造一个文件（可控制修改时间）。</summary>
    private void WriteFile(string siteRelativePath, DateTime modifiedUtc)
    {
        var path = Path.Combine(_spRoot, siteRelativePath.TrimStart('/').Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "test-content-" + Guid.NewGuid().ToString("N"));
        File.SetLastWriteTimeUtc(path, modifiedUtc);
    }

    private async Task<ArchivePolicy> CreatePolicyAsync(bool requireApproval, string siteUrl = "http://sp/sites/siteA")
    {
        await using var db = Db();
        var policy = new ArchivePolicy
        {
            Name = "scanstream-" + Guid.NewGuid().ToString("N"),
            ScopeSiteUrl = siteUrl,
            LastModifiedDays = 30,   // 必须有积极条件，否则扫描器不归档（避免无差别全选）
            RequireApproval = requireApproval,
            Enabled = true,
            CreatedAt = AsOf, UpdatedAt = AsOf, CreatedBy = "test"
        };
        db.ArchivePolicies.Add(policy);
        await db.SaveChangesAsync();
        return policy;
    }

    public void Dispose()
    {
        TestSqlServer.DropDatabase(_dbName);
        try { if (Directory.Exists(_spRoot)) Directory.Delete(_spRoot, true); } catch { }
    }

    [Fact]
    public async Task StreamScan_NoApprovalPolicy_CreatesItemAndJobWithSiteUrl()
    {
        await SeedAsync();
        WriteFile("/sites/siteA/Shared Documents/old-build.zip", AsOf.AddDays(-60));
        var policy = await CreatePolicyAsync(requireApproval: false);

        var gateway = new LocalFileSharePointGateway(_spRoot);
        await using var db = Db();
        var created = await new ArchiveCandidateScanJob(gateway, "SP2019-FARM-01").RunAsync(db, AsOf);

        Assert.Equal(1, created);
        var item = await db.ArchiveItems.SingleAsync(i => i.PolicyId == policy.Id);
        Assert.Equal("ArchivePending", item.Status);                    // 边扫描边归档：直接可执行
        Assert.Equal("http://sp/sites/siteA", item.SiteUrl);
        Assert.NotNull(item.UrlHash);                                   // 幂等键已写入
        Assert.Equal(16, item.UrlHash!.Length);

        var job = await db.ArchiveJobs.SingleAsync(j => j.ArchiveId == item.ArchiveId);
        Assert.Equal("ArchivePending", job.Status);
        Assert.Equal("http://sp/sites/siteA", job.SiteUrl);             // site_url 冗余，claim 按 site 路由
        Assert.Equal(1, job.Priority);
    }

    [Fact]
    public async Task IncrementalScan_Watermark_SkipsUnchangedFiles()
    {
        await SeedAsync();
        WriteFile("/sites/siteA/Shared Documents/old-build.zip", AsOf.AddDays(-60));
        var policy = await CreatePolicyAsync(requireApproval: false);

        var gateway = new LocalFileSharePointGateway(_spRoot);
        var scan1 = AsOf.AddHours(1);

        // 第一轮全量扫描 → 入队 1 个 + 推进水位
        await using (var db = Db())
        {
            var created = await new ArchiveCandidateScanJob(gateway, "SP2019-FARM-01").RunAsync(db, scan1);
            Assert.Equal(1, created);
            var state = await db.ArchiveScanStates.SingleAsync(s => s.PolicyId == policy.Id);
            Assert.Equal("Idle", state.ScanStatus);
            Assert.NotNull(state.WatermarkUtc);
            Assert.Equal(1, state.ItemsQueuedTotal);
        }

        // 水位之后新增文件（不重复扫旧文件）；modified 需满足 LastModifiedDays=30 条件
        WriteFile("/sites/siteA/Shared Documents/new-file.txt", AsOf.AddDays(-40));
        var scan2 = scan1.AddHours(2);

        await using (var db = Db())
        {
            var created = await new ArchiveCandidateScanJob(gateway, "SP2019-FARM-01").RunAsync(db, scan2);
            Assert.Equal(1, created);                                    // 只入队新文件
            var items = await db.ArchiveItems.Where(i => i.PolicyId == policy.Id).ToListAsync();
            Assert.Equal(2, items.Count);                                // 旧文件未重复入队
            Assert.Contains(items, i => i.FileName == "new-file.txt");
            var state = await db.ArchiveScanStates.SingleAsync(s => s.PolicyId == policy.Id);
            Assert.NotNull(state.WatermarkUtc);
        }
    }

    [Fact]
    public async Task UrlHashUniqueIndex_RejectsDuplicate_OnEnsureCreatedDatabase()
    {
        // PRD V1.1 A11：ux_archive_item_site_url 过滤唯一索引必须在 EnsureCreated 建库生效——
        // 相同 url_hash 的第二条 INSERT 抛 DbUpdateException（SaveBatchAsync 捕获后走幂等兜底路径）
        await SeedAsync();
        var urlHash = new byte[16];   // 全零哈希：两条相同
        await using (var db = Db())
        {
            db.ArchiveItems.Add(new ArchiveItem
            {
                ArchiveId = "ARC-DUP-1", SiteUrl = "http://sp/sites/siteA", OriginalUrl = "/Shared Documents/dup.txt",
                FileName = "dup.txt", FileLength = 1, Status = "ArchivePending", UrlHash = urlHash
            });
            await db.SaveChangesAsync();
        }
        await using (var db = Db())
        {
            db.ArchiveItems.Add(new ArchiveItem
            {
                ArchiveId = "ARC-DUP-2", SiteUrl = "http://sp/sites/siteA", OriginalUrl = "/Shared Documents/dup.txt",
                FileName = "dup.txt", FileLength = 1, Status = "ArchivePending", UrlHash = urlHash
            });
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        }
    }

    [Fact]
    public async Task BatchBoundary500_PersistsScanState()
    {
        // review 修复回归：ScanGroupAsync 批次（perPolicyCreated % 500）内 SaveBatchAsync 的 ChangeTracker.Clear
        // 会分离 scan_state，状态/水位必须重新 Attach 才持久化——跨 500 边界后 Idle + watermark 仍须落库。
        // 0-hit 扫描无法回归此 bug（无批次 Clear 触发），必须跨批次边界。
        await SeedAsync();
        for (int i = 0; i < 510; i++)
            WriteFile($"/sites/siteA/Shared Documents/batch-{i:000}.txt", AsOf.AddDays(-60));
        var policy = await CreatePolicyAsync(requireApproval: false);

        var gateway = new LocalFileSharePointGateway(_spRoot);
        await using (var db = Db())
        {
            var created = await new ArchiveCandidateScanJob(gateway, "SP2019-FARM-01").RunAsync(db, AsOf);
            Assert.Equal(510, created);
        }
        await using (var db = Db())
        {
            var state = await db.ArchiveScanStates.SingleAsync(s => s.PolicyId == policy.Id);
            Assert.Equal("Idle", state.ScanStatus);          // 修复前：批次 Clear 分离后 Running 不落库（无行或卡 Running）
            Assert.NotNull(state.WatermarkUtc);
            Assert.Equal(510, state.ItemsQueuedTotal);
            Assert.Equal(510, await db.ArchiveItems.CountAsync(i => i.PolicyId == policy.Id));
        }
    }

    [Fact]
    public async Task ApprovalPolicy_Scan_CreatesCandidateWithoutJob()
    {
        await SeedAsync();
        WriteFile("/sites/siteA/Shared Documents/old-build.zip", AsOf.AddDays(-60));
        var policy = await CreatePolicyAsync(requireApproval: true);

        var gateway = new LocalFileSharePointGateway(_spRoot);
        await using var db = Db();
        var created = await new ArchiveCandidateScanJob(gateway, "SP2019-FARM-01").RunAsync(db, AsOf);

        Assert.Equal(1, created);
        var item = await db.ArchiveItems.SingleAsync(i => i.PolicyId == policy.Id);
        Assert.Equal("Candidate", item.Status);                          // 需审批：仍建候选
        Assert.False(await db.ArchiveJobs.AnyAsync(j => j.ArchiveId == item.ArchiveId));  // 不建任务
    }

    [Fact]
    public async Task ParallelGroups_MultipleSites_IndependentDbContexts()
    {
        // PRD V1.1 R7：按网站集分组并行，每组独立 DbContext（EF 非线程安全）——3 网站集 × 各 2 文件同时入队
        await SeedAsync();
        foreach (var site in new[] { "siteA", "siteB", "siteC" })
        {
            WriteFile($"/sites/{site}/Shared Documents/{site}-1.txt", AsOf.AddDays(-60));
            WriteFile($"/sites/{site}/Shared Documents/{site}-2.txt", AsOf.AddDays(-60));
            await CreatePolicyAsync(requireApproval: false, siteUrl: $"http://sp/sites/{site}");
        }

        // 用 DI 容器构建 IServiceScopeFactory（Job 并行组分支），模拟 Worker 宿主环境
        var services = new ServiceCollection();
        services.AddDbContext<MonitoringDbContext>(o => o.UseSqlServer(TestSqlServer.ConnectionString(_dbName)).UseSnakeCaseNamingConvention());
        await using var sp = services.BuildServiceProvider();
        var scopeFactory = sp.GetRequiredService<IServiceScopeFactory>();

        await using (var db = Db())
        {
            var created = await new ArchiveCandidateScanJob(new LocalFileSharePointGateway(_spRoot), "SP2019-FARM-01", scopeFactory).RunAsync(db, AsOf);
            // 先看数据库实际入队数（created 是并行计数，最终以库为准）
            var items = await db.ArchiveItems.CountAsync();
            Assert.Equal(6, items);
            Assert.Equal(6, created);                                    // 3 组 × 2 文件全部入队
        }
        await using (var db = Db())
        {
            Assert.Equal(6, await db.ArchiveItems.CountAsync());
            Assert.Equal(6, await db.ArchiveJobs.CountAsync());
            Assert.Equal(3, await db.ArchiveScanStates.CountAsync());    // 每策略一行水位
        }
    }
}
