using System.Security.Cryptography;
using System.Text;
using Archive.Core;
using Archive.Core.Abstractions;
using Archive.Core.Jobs;
using Archive.Core.Models;
using Archive.Core.SharePoint;
using Archive.Core.Storage;
using Xunit.Abstractions;

namespace Archive.Core.Tests;

/// <summary>
/// PRD v3 R9（还原）：归档 blob 存在但 **Manifest 缺失** 时，仍应能用中心下发的 SHA256 做完整性校验并还原。
/// 现场事故（2026-09-19）：真机按需水合（A15 降级链）报 FileNotFound（"归档文件或清单不存在"），
/// 而读路径（/api/archive/open）能正常返回内容——用户根本无法取回可读内容。
/// </summary>
public class RestoreWithoutManifestTests : IDisposable
{
    private readonly string _spRoot;
    private readonly string _storeRoot;
    private readonly LocalFileSharePointGateway _gw;
    private readonly LocalArchiveStorage _storage;
    private readonly ITestOutputHelper _output;

    public RestoreWithoutManifestTests(ITestOutputHelper output)
    {
        _output = output;
        _spRoot = Path.Combine(Path.GetTempPath(), "restore-nomanifest-sp-" + Guid.NewGuid().ToString("N"));
        _storeRoot = Path.Combine(Path.GetTempPath(), "restore-nomanifest-store-" + Guid.NewGuid().ToString("N"));
        _gw = new LocalFileSharePointGateway(_spRoot);
        _storage = new LocalArchiveStorage(_storeRoot);
    }

    private const string Site = "https://sp.local/sites/A";
    private const string Target = "/sites/A/Shared Documents/report.bin";

    /// <summary>写入归档 blob（不写 Manifest），返回其 SHA256。</summary>
    private async Task<string> SeedBlobOnlyAsync(string archiveId, byte[] content)
    {
        using (var s = await _storage.OpenStagingWriteAsync(archiveId))
            await s.WriteAsync(content);
        Assert.True(await _storage.CommitAsync(archiveId));
        return Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
    }

    private RestoreWorkItem Work(string archiveId, string? expectedSha, ConflictMode mode = ConflictMode.Overwrite) => new()
    {
        ArchiveId = archiveId,
        TargetSiteUrl = Site,
        TargetServerRelativeUrl = Target,
        RequestedByLogin = "domain\\u1",
        ExpectedSha256 = expectedSha,
        ConflictMode = mode
    };

    [Fact]
    public async Task Restore_Succeeds_WhenManifestMissing_ButExpectedShaProvided()
    {
        var archiveId = "ARC-NOMAN-" + Guid.NewGuid().ToString("N").Substring(0, 6);
        var content = Encoding.UTF8.GetBytes("archived content without manifest");
        var sha = await SeedBlobOnlyAsync(archiveId, content);
        _gw.PutFile(Target, Encoding.UTF8.GetBytes("[SPS-ARCHIVED-V1] placeholder"));   // 占位就在原路径

        var runner = new RestoreJobRunner(_gw, _storage);
        var outcome = await runner.RunRestoreAsync(Work(archiveId, sha));

        Assert.True(outcome.Success, outcome.Message);
        var restored = await File.ReadAllBytesAsync(Path.Combine(_spRoot, Target.TrimStart('/').Replace('/', Path.DirectorySeparatorChar)));
        Assert.Equal(content, restored);
        _output.WriteLine($"还原成功：{restored.Length} 字节（无 Manifest，用中心 SHA256 校验）");
    }

    [Fact]
    public async Task Restore_FailsNotFound_WhenManifestMissing_AndNoExpectedSha()
    {
        var archiveId = "ARC-NOMAN-" + Guid.NewGuid().ToString("N").Substring(0, 6);
        await SeedBlobOnlyAsync(archiveId, Encoding.UTF8.GetBytes("content"));

        var runner = new RestoreJobRunner(_gw, _storage);
        var outcome = await runner.RunRestoreAsync(Work(archiveId, expectedSha: null));

        Assert.False(outcome.Success);
        Assert.Equal(ArchiveResultCode.FileNotFound, outcome.Code);
    }

    [Fact]
    public async Task Restore_FailsHashMismatch_WhenExpectedShaDoesNotMatchBlob()
    {
        var archiveId = "ARC-NOMAN-" + Guid.NewGuid().ToString("N").Substring(0, 6);
        await SeedBlobOnlyAsync(archiveId, Encoding.UTF8.GetBytes("real content"));

        var runner = new RestoreJobRunner(_gw, _storage);
        var outcome = await runner.RunRestoreAsync(Work(archiveId, new string('a', 64)));

        Assert.False(outcome.Success);
        Assert.Equal(ArchiveResultCode.HashMismatch, outcome.Code);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_spRoot)) Directory.Delete(_spRoot, true); } catch { }
        try { if (Directory.Exists(_storeRoot)) Directory.Delete(_storeRoot, true); } catch { }
    }
}
