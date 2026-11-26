using System.Text;
using Archive.Core.Models;
using Archive.Core.Scan;
using Archive.Core.SharePoint;

namespace Archive.Core.Tests;

/// <summary>
/// PRD v3 R4/R5：FastScan 执行器（DB 发现 → 条件判定 → 分批上报 → SOM 复核回传）。
/// 核心不变量：复核未通过的文件绝不允许在中心侧变成归档任务（因此不会删源）。
/// </summary>
public class FastScanRunnerTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 5, 31, 0, 0, 0, DateTimeKind.Utc);
    private const long MB = 1024 * 1024;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "fsrun_" + Guid.NewGuid().ToString("N"));
    private readonly LocalFileSharePointGateway _gateway;

    public FastScanRunnerTests() => _gateway = new LocalFileSharePointGateway(_root);
    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }

    private sealed class FakeSource : IFastScanSource
    {
        public FastScanScope? Scope { get; set; } = new FastScanScope
        {
            SiteUrl = "https://sp/sites/A", SiteId = Guid.NewGuid(), RootWebId = Guid.NewGuid(), RootPath = "sites/A"
        };
        public List<FastScanRow> Rows { get; } = new();
        public int ResolveCalls { get; private set; }

        public Task<FastScanScope?> ResolveScopeAsync(string siteUrl, CancellationToken ct = default)
        { ResolveCalls++; return Task.FromResult(Scope); }

        public async Task ReadRowsAsync(FastScanScope scope, Func<FastScanRow, CancellationToken, Task> onRow, CancellationToken ct = default)
        {
            foreach (var row in Rows)
            {
                ct.ThrowIfCancellationRequested();
                await onRow(row, ct);
            }
        }
    }

    private sealed class FakeCenter : IFastScanCenter
    {
        public List<AgentPolicySpec> Policies { get; } = new();
        public List<FastScanUploadBatch> Uploads { get; } = new();
        public List<(string RunId, IReadOnlyList<FastScanReviewDecision> Decisions)> Reviews { get; } = new();
        public bool UploadResult { get; set; } = true;
        public bool ReviewResult { get; set; } = true;

        public Task<IReadOnlyList<AgentPolicySpec>> GetPoliciesAsync(string siteUrl, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<AgentPolicySpec>>(Policies);

        public Task<bool> UploadAsync(FastScanUploadBatch batch, CancellationToken ct = default)
        { Uploads.Add(batch); return Task.FromResult(UploadResult); }

        // 本轮扫描摘要（允许空 items）：单独收集，便于断言"候选为 0 也要上报"
        public List<FastScanUploadBatch> RoundReports { get; } = new();
        public Task<bool> ReportScanRoundAsync(FastScanUploadBatch batch, CancellationToken ct = default)
        { RoundReports.Add(batch); return Task.FromResult(UploadResult); }

        public Task<bool> SubmitReviewAsync(string runId, IReadOnlyList<FastScanReviewDecision> decisions, CancellationToken ct = default)
        { Reviews.Add((runId, decisions)); return Task.FromResult(ReviewResult); }
    }

    private static FastScanRow Row(string dir, string leaf, long length, DateTime modified)
        => new() { DirName = dir, LeafName = leaf, Type = 0, Length = length, ModifiedUtc = modified, CreatedUtc = modified.AddDays(-400) };

    private static AgentPolicySpec Policy(long id = 1, int? minMb = 10, int? maxMb = null) => new()
    {
        PolicyId = id, Name = "p" + id, ScopeSiteUrl = "https://sp/sites/A",
        LastModifiedDays = 180, MinFileSizeMb = minMb, MaxFileSizeMb = maxMb, RequireApproval = false
    };

    private void PutReal(string sru, long length, DateTime modified, bool checkedOut = false)
    {
        _gateway.PutFile(sru, Encoding.ASCII.GetBytes("x"));
        _gateway.Configure(sru, o => { o.Length = length; o.ModifiedUtc = modified; o.IsCheckedOut = checkedOut; });
    }

    private FastScanRunner Runner(FakeSource src, FakeCenter center, FastScanRunnerOptions? opts = null)
        => new(src, center, _gateway, opts ?? new FastScanRunnerOptions(), new FixedClock(Now));

    private sealed class FixedClock : Archive.Core.Abstractions.IClock
    {
        private readonly DateTime _now;
        public FixedClock(DateTime now) => _now = now;
        public DateTime UtcNow => _now;
    }

    [Fact]
    public async Task RunOnce_FiltersAndReviews_OnlyMatchingFilesUploaded()
    {
        var src = new FakeSource();
        src.Rows.Add(Row("sites/A/Shared Documents", "keep.zip", 60 * MB, Now.AddDays(-400)));
        src.Rows.Add(Row("sites/A/Shared Documents", "small.zip", 1 * MB, Now.AddDays(-400)));
        src.Rows.Add(Row("sites/A/_catalogs/masterpage", "sys.zip", 60 * MB, Now.AddDays(-400)));   // 系统路径
        src.Rows.Add(new FastScanRow { DirName = "sites/A", LeafName = "folder", Type = 1 });
        PutReal("/sites/A/Shared Documents/keep.zip", 60 * MB, Now.AddDays(-400));

        var center = new FakeCenter();
        center.Policies.Add(Policy());

        var result = await Runner(src, center).RunOnceAsync(new[] { "https://sp/sites/A" });

        Assert.True(result.Ok, string.Join(";", result.Errors));
        Assert.Equal(1, result.SitesScanned);
        Assert.Equal(4, result.RowsRead);
        Assert.Equal(1, result.Candidates);
        Assert.Equal(1, result.Uploaded);
        Assert.Equal(1, result.Verified);
        Assert.Equal(0, result.Rejected);

        var upload = Assert.Single(center.Uploads);
        var item = Assert.Single(upload.Items);
        Assert.Equal("/sites/A/Shared Documents/keep.zip", item.File.ServerRelativeUrl);
        var review = Assert.Single(center.Reviews);
        Assert.True(review.Decisions.Single().Verified);
        Assert.Equal(upload.RunId.ToString(), review.RunId);
    }

    [Fact]
    public async Task Review_Rejects_ChangedMissingAndProtectedFiles()
    {
        var src = new FakeSource();
        src.Rows.Add(Row("sites/A/Shared Documents", "changed.zip", 60 * MB, Now.AddDays(-400)));
        src.Rows.Add(Row("sites/A/Shared Documents", "missing.zip", 60 * MB, Now.AddDays(-400)));
        src.Rows.Add(Row("sites/A/Shared Documents", "checkedout.zip", 60 * MB, Now.AddDays(-400)));
        PutReal("/sites/A/Shared Documents/changed.zip", 61 * MB, Now.AddDays(-400));               // 大小变了
        PutReal("/sites/A/Shared Documents/checkedout.zip", 60 * MB, Now.AddDays(-400), true);      // 签出

        var center = new FakeCenter();
        center.Policies.Add(Policy());

        var result = await Runner(src, center).RunOnceAsync(new[] { "https://sp/sites/A" });

        Assert.Equal(3, result.Candidates);
        Assert.Equal(0, result.Verified);
        Assert.Equal(3, result.Rejected);
        var decisions = center.Reviews.Single().Decisions.ToDictionary(d => d.Url, d => d);
        Assert.Contains("大小已变化", decisions["/sites/A/Shared Documents/changed.zip"].Error);
        Assert.Contains("文件不存在", decisions["/sites/A/Shared Documents/missing.zip"].Error);
        Assert.Contains("签出", decisions["/sites/A/Shared Documents/checkedout.zip"].Error);
    }

    [Fact]
    public async Task Upload_ChunksByBatchSize_WithSameRunId()
    {
        var src = new FakeSource();
        for (var i = 0; i < 5; i++)
        {
            var leaf = $"f{i}.zip";
            src.Rows.Add(Row("sites/A/Shared Documents", leaf, 60 * MB, Now.AddDays(-400)));
            PutReal("/sites/A/Shared Documents/" + leaf, 60 * MB, Now.AddDays(-400));
        }
        var center = new FakeCenter();
        center.Policies.Add(Policy());

        var result = await Runner(src, center, new FastScanRunnerOptions { UploadBatchSize = 2 })
            .RunOnceAsync(new[] { "https://sp/sites/A" });

        Assert.Equal(5, result.Uploaded);
        Assert.Equal(3, center.Uploads.Count);
        Assert.Equal(new[] { 2, 2, 1 }, center.Uploads.Select(u => u.Items.Count).ToArray());
        Assert.Single(center.Uploads.Select(u => u.RunId).Distinct());
        Assert.Equal(5, center.Reviews.Sum(r => r.Decisions.Count));
    }

    [Fact]
    public async Task MaxCandidatesPerPolicy_CapsUploads()
    {
        var src = new FakeSource();
        for (var i = 0; i < 5; i++)
        {
            var leaf = $"g{i}.zip";
            src.Rows.Add(Row("sites/A/Shared Documents", leaf, 60 * MB, Now.AddDays(-400)));
            PutReal("/sites/A/Shared Documents/" + leaf, 60 * MB, Now.AddDays(-400));
        }
        var center = new FakeCenter();
        center.Policies.Add(Policy());

        var result = await Runner(src, center, new FastScanRunnerOptions { MaxCandidatesPerPolicy = 3 })
            .RunOnceAsync(new[] { "https://sp/sites/A" });

        Assert.Equal(3, result.Candidates);
        Assert.Equal(3, result.Uploaded);
    }

    [Fact]
    public async Task UploadFailure_RecordsError_AndSkipsReview()
    {
        var src = new FakeSource();
        src.Rows.Add(Row("sites/A/Shared Documents", "a.zip", 60 * MB, Now.AddDays(-400)));
        PutReal("/sites/A/Shared Documents/a.zip", 60 * MB, Now.AddDays(-400));
        var center = new FakeCenter { UploadResult = false };
        center.Policies.Add(Policy());

        var result = await Runner(src, center).RunOnceAsync(new[] { "https://sp/sites/A" });

        Assert.False(result.Ok);
        Assert.Equal(0, result.Uploaded);
        Assert.Empty(center.Reviews);
        Assert.Contains(result.Errors, e => e.Contains("候选上报失败"));
    }

    [Fact]
    public async Task NoPolicies_SkipsSite_WithoutResolvingScope()
    {
        var src = new FakeSource();
        var center = new FakeCenter();

        var result = await Runner(src, center).RunOnceAsync(new[] { "https://sp/sites/A" });

        Assert.True(result.Ok);
        Assert.Equal(0, result.SitesScanned);
        Assert.Equal(0, src.ResolveCalls);
    }

    [Fact]
    public void DiscoverySql_IsReadOnly_AndPathsNormalized()
    {
        Assert.DoesNotContain("INSERT", FastScanDiscoverySql.ConfigDbContentDatabase);
        Assert.DoesNotContain("UPDATE", FastScanDiscoverySql.ConfigDbContentDatabase);
        Assert.DoesNotContain("DELETE", FastScanDiscoverySql.ConfigDbContentDatabase);
        Assert.Contains("dbo.SiteMap", FastScanDiscoverySql.ConfigDbContentDatabase);
        Assert.Contains("dbo.Objects", FastScanDiscoverySql.ConfigDbContentDatabase);
        Assert.Contains("DeleteTransactionId", FastScanDiscoverySql.ConfigDbContentDatabase);

        Assert.DoesNotContain("INSERT", FastScanDiscoverySql.ContentDbRootWeb);
        Assert.Contains("dbo.Webs", FastScanDiscoverySql.ContentDbRootWeb);
        Assert.Contains("ParentWebId", FastScanDiscoverySql.ContentDbRootWeb);
        Assert.Contains("RootWebId", FastScanDiscoverySql.ContentDbRootWeb);
        Assert.Contains("AuditFlags", FastScanDiscoverySql.ContentDbRootWeb);

        Assert.Equal("/sites/A", FastScanDiscoverySql.SiteMapPath("https://sp/sites/A/"));
        Assert.Equal("/sites/A", FastScanDiscoverySql.SiteMapPath("/sites/A"));
        Assert.Equal("/", FastScanDiscoverySql.SiteMapPath("https://sp/"));
        Assert.Equal("sites/A", FastScanDiscoverySql.RootPath("https://sp/sites/A"));
    }
}
