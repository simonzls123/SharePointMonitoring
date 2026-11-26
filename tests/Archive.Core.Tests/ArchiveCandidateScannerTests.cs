using System.Text;
using Archive.Core.Abstractions;
using Archive.Core.Models;
using Archive.Core.Scan;
using Archive.Core.SharePoint;

namespace Archive.Core.Tests;

public class ArchiveCandidateScannerTests : IDisposable
{
    private readonly string _root;
    private readonly LocalFileSharePointGateway _gateway;
    private static readonly DateTime Now = new(2026, 5, 31, 0, 0, 0, DateTimeKind.Utc);
    private const long MB = 1024 * 1024;

    private sealed class StreamingGateway : ISharePointGateway, ISharePointFileEnumerator
    {
        private readonly IReadOnlyList<SharePointFileInfo> _files;

        public StreamingGateway(IReadOnlyList<SharePointFileInfo> files) => _files = files;

        public bool ListFilesCalled { get; private set; }
        public int EnumeratedCount { get; private set; }

        public async Task EnumerateFilesAsync(string siteUrl, string folderServerRelativeUrl, Func<SharePointFileInfo, CancellationToken, Task> onFile, CancellationToken ct = default)
        {
            foreach (var file in _files)
            {
                ct.ThrowIfCancellationRequested();
                EnumeratedCount++;
                await onFile(file, ct);
            }
        }

        public Task<IReadOnlyList<SharePointFileInfo>> ListFilesAsync(string siteUrl, string folderServerRelativeUrl, CancellationToken ct = default)
        {
            ListFilesCalled = true;
            return Task.FromResult(_files);
        }

        public Task<SharePointFileInfo?> GetFileInfoAsync(string siteUrl, string serverRelativeUrl, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Stream> OpenReadAsync(string siteUrl, string serverRelativeUrl, CancellationToken ct = default) => throw new NotSupportedException();
        public Task WriteFileAsync(string siteUrl, string serverRelativeUrl, Stream content, bool overwrite, CancellationToken ct = default) => throw new NotSupportedException();
        public Task DeleteFileAsync(string siteUrl, string serverRelativeUrl, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> ExistsAsync(string siteUrl, string serverRelativeUrl, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<string> CreateShortcutAsync(ShortcutInfo info, CancellationToken ct = default) => throw new NotSupportedException();
        public Task RemoveShortcutAsync(string siteUrl, string shortcutUrl, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> UserHasAccessAsync(string siteUrl, string serverRelativeUrl, string userLogin, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<SharePointAuditEntry>> QueryAuditEntriesAsync(string siteUrl, DateTime sinceUtc, DateTime untilUtc, int maxRows, CancellationToken ct = default) => throw new NotSupportedException();
    }

    public ArchiveCandidateScannerTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "arcscan_" + Guid.NewGuid().ToString("N"));
        _gateway = new LocalFileSharePointGateway(_root);
    }

    private void Put(string sru, long lengthBytes, DateTime modified, bool checkedOut = false)
    {
        _gateway.PutFile(sru, Encoding.ASCII.GetBytes("x"));
        _gateway.Configure(sru, o => { o.Length = lengthBytes; o.ModifiedUtc = modified; o.IsCheckedOut = checkedOut; });
    }

    [Fact]
    public async Task Scan_AppliesAllConditionsAndExclusions()
    {
        const string lib = "/sites/projectA/Shared Documents";
        Put($"{lib}/a.zip", 60 * MB, Now.AddDays(-200));               // 命中
        Put($"{lib}/recent.zip", 60 * MB, Now.AddDays(-3));            // 最近修改保护
        Put($"{lib}/small.zip", 1 * MB, Now.AddDays(-200));           // 太小
        Put($"{lib}/report.pdf", 60 * MB, Now.AddDays(-200));        // 扩展名不符
        Put($"{lib}/checkedout.zip", 60 * MB, Now.AddDays(-200), checkedOut: true); // 签出
        Put($"{lib}/Legal/secret.zip", 60 * MB, Now.AddDays(-200));  // 排除路径

        var policy = new ArchivePolicySpec
        {
            ScopeSiteUrl = "https://sp.contoso.local/sites/projectA",
            FolderServerRelativeUrl = lib,
            LastModifiedDays = 180,
            MinFileSizeBytes = 50 * MB,
            IncludeExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".zip" },
            ExcludePaths = new List<string> { "/Legal" },
            RecentModifyGuardDays = 7,
            ExcludeProtected = true
        };

        var scanner = new ArchiveCandidateScanner(_gateway);
        var candidates = await scanner.ScanAsync(policy, Now);

        var c = Assert.Single(candidates);
        Assert.Equal("a.zip", c.File.FileName);
        Assert.Contains("180", c.Reason);
        Assert.Contains("50MB", c.Reason);
        Assert.Contains(".zip", c.Reason);
    }

    /// <summary>
    /// PRD v3 R1/A1：策略的"文件夹"范围必须生效。
    /// 现场事故（2026-09-19 真机 E2E 截图）：FastScan 按站点扫描、判定里没有文件夹过滤，
    /// 同站点其它文件夹的文件被记到"先命中的策略"名下（策略统计里"已归档"恒为 0，文件却在被归档）。
    /// </summary>
    [Fact]
    public async Task Scan_RespectsFolderScope_AndExcludesOtherFolders()
    {
        const string inFolder = "/sites/projectA/Shared Documents/e2e-r14";
        Put($"{inFolder}/wanted.bin", 1 * MB, Now.AddDays(-30));
        Put("/sites/projectA/Shared Documents/other/not-wanted.bin", 1 * MB, Now.AddDays(-30));   // 同库别的文件夹
        Put("/sites/projectA/Documents/not-wanted-2.bin", 1 * MB, Now.AddDays(-30));              // 同站别的库

        var policy = new ArchivePolicySpec
        {
            ScopeSiteUrl = "https://sp.contoso.local/sites/projectA",
            FolderServerRelativeUrl = inFolder,
            IncludeExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".bin" },
            ExcludeProtected = true,
            RecentModifyGuardDays = 7
        };

        var scanner = new ArchiveCandidateScanner(_gateway);
        var candidates = await scanner.ScanAsync(policy, Now);

        var c = Assert.Single(candidates);
        Assert.Equal("wanted.bin", c.File.FileName);
        Assert.Contains("在文件夹", c.Reason);
    }

    [Fact]
    public async Task Evaluate_FolderScope_EmptyOrRootMeansWholeSite()
    {
        var file = new SharePointFileInfo
        {
            SiteUrl = "https://sp.contoso.local/sites/projectA",
            ServerRelativeUrl = "/sites/projectA/Shared Documents/any.bin",
            FileName = "any.bin", Length = 1024, ModifiedUtc = Now.AddDays(-30), CreatedUtc = Now.AddDays(-60)
        };
        var spec = new ArchivePolicySpec
        {
            IncludeExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".bin" },
            RecentModifyGuardDays = 7
        };
        Assert.NotNull(ArchiveCandidateScanner.Evaluate(file, spec, Now));   // 无文件夹限制：全站
        spec.FolderServerRelativeUrl = "/";
        Assert.NotNull(ArchiveCandidateScanner.Evaluate(file, spec, Now));   // "/" 同样表示全站
    }

    [Fact]
    public async Task ScanEach_UsesStreamingEnumerator_WhenGatewaySupportsIt()
    {
        var files = new[]
        {
            new SharePointFileInfo
            {
                ServerRelativeUrl = "/sites/projectA/Shared Documents/a.zip",
                FileName = "a.zip",
                Length = 60 * MB,
                CreatedUtc = Now.AddDays(-300),
                ModifiedUtc = Now.AddDays(-200)
            },
            new SharePointFileInfo
            {
                ServerRelativeUrl = "/sites/projectA/Shared Documents/recent.zip",
                FileName = "recent.zip",
                Length = 60 * MB,
                CreatedUtc = Now.AddDays(-300),
                ModifiedUtc = Now.AddDays(-3)
            }
        };
        var gateway = new StreamingGateway(files);
        var scanner = new ArchiveCandidateScanner(gateway);
        var policy = new ArchivePolicySpec
        {
            ScopeSiteUrl = "https://sp.contoso.local/sites/projectA",
            FolderServerRelativeUrl = "/sites/projectA/Shared Documents",
            LastModifiedDays = 180,
            MinFileSizeBytes = 50 * MB,
            RecentModifyGuardDays = 7
        };
        var hits = new List<ArchiveCandidate>();

        var scanned = await scanner.ScanEachAsync(policy, Now, (candidate, _) =>
        {
            hits.Add(candidate);
            return Task.CompletedTask;
        });

        Assert.Equal(1, scanned);
        Assert.Single(hits);
        Assert.Equal(2, gateway.EnumeratedCount);
        Assert.False(gateway.ListFilesCalled);
    }

    [Fact]
    public void Evaluate_ExcludesProtectedFile()
    {
        var file = new SharePointFileInfo { ServerRelativeUrl = "/x/a.zip", FileName = "a.zip", Length = 100 * MB, ModifiedUtc = Now.AddDays(-300), IsRecord = true };
        var policy = new ArchivePolicySpec { MinFileSizeBytes = 50 * MB, LastModifiedDays = 180 };
        Assert.Null(ArchiveCandidateScanner.Evaluate(file, policy, Now));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }
}
