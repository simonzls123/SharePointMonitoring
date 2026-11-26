using System.Text;
using Archive.Core;
using Archive.Core.Abstractions;
using Archive.Core.Jobs;
using Archive.Core.Models;
using Archive.Core.Open;
using Archive.Core.SharePoint;
using Archive.Core.Storage;

namespace Archive.Core.Tests;

/// <summary>
/// 归档与还原全流程集成测试（验收 AC-17 归档执行、AC-18 占位入口、AC-19 还原、AC-20 稳定性）。
/// 使用本地文件模拟网关 + 本地归档存储，覆盖成功、幂等、保护、权限、校验、冲突等路径。
/// </summary>
public class ArchiveRestoreFlowTests : IDisposable
{
    private sealed class TestClock : IClock { public DateTime UtcNow { get; set; } = new(2026, 5, 31, 10, 0, 0, DateTimeKind.Utc); }

    private sealed class CorruptingAfterCommitStorage : IArchiveStorage
    {
        private readonly LocalArchiveStorage _inner;

        public CorruptingAfterCommitStorage(LocalArchiveStorage inner) => _inner = inner;

        public Task<Stream> OpenStagingWriteAsync(string archiveId, CancellationToken ct = default) => _inner.OpenStagingWriteAsync(archiveId, ct);

        public async Task<bool> CommitAsync(string archiveId, CancellationToken ct = default)
        {
            var ok = await _inner.CommitAsync(archiveId, ct);
            if (ok) File.WriteAllBytes(_inner.GetStoragePath(archiveId), Encoding.ASCII.GetBytes("corrupted"));
            return ok;
        }

        public Task<Stream> OpenReadAsync(string archiveId, CancellationToken ct = default) => _inner.OpenReadAsync(archiveId, ct);
        public Task WriteManifestAsync(Manifest manifest, CancellationToken ct = default) => _inner.WriteManifestAsync(manifest, ct);
        public Task<Manifest?> ReadManifestAsync(string archiveId, CancellationToken ct = default) => _inner.ReadManifestAsync(archiveId, ct);
        public Task<bool> ExistsAsync(string archiveId, CancellationToken ct = default) => _inner.ExistsAsync(archiveId, ct);
        public Task DeleteAsync(string archiveId, CancellationToken ct = default) => _inner.DeleteAsync(archiveId, ct);
        public Task<bool> ReferenceContentAsync(string archiveId, string canonicalArchiveId, CancellationToken ct = default) => _inner.ReferenceContentAsync(archiveId, canonicalArchiveId, ct);
        public string GetStoragePath(string archiveId) => _inner.GetStoragePath(archiveId);
        public string GetManifestPath(string archiveId) => _inner.GetManifestPath(archiveId);
        public Task<bool> IsAvailableAsync(CancellationToken ct = default) => _inner.IsAvailableAsync(ct);
    }

    private sealed class DeleteFailingGateway : ISharePointGateway
    {
        private readonly ISharePointGateway _inner;

        public DeleteFailingGateway(ISharePointGateway inner) => _inner = inner;

        public bool FailDeletes { get; set; } = true;

        public Task<SharePointFileInfo?> GetFileInfoAsync(string siteUrl, string serverRelativeUrl, CancellationToken ct = default)
            => _inner.GetFileInfoAsync(siteUrl, serverRelativeUrl, ct);

        public Task<Stream> OpenReadAsync(string siteUrl, string serverRelativeUrl, CancellationToken ct = default)
            => _inner.OpenReadAsync(siteUrl, serverRelativeUrl, ct);

        public Task WriteFileAsync(string siteUrl, string serverRelativeUrl, Stream content, bool overwrite, CancellationToken ct = default)
            => _inner.WriteFileAsync(siteUrl, serverRelativeUrl, content, overwrite, ct);

        public Task DeleteFileAsync(string siteUrl, string serverRelativeUrl, CancellationToken ct = default)
            => FailDeletes ? throw new IOException("simulated source delete failure") : _inner.DeleteFileAsync(siteUrl, serverRelativeUrl, ct);

        public Task<bool> ExistsAsync(string siteUrl, string serverRelativeUrl, CancellationToken ct = default)
            => _inner.ExistsAsync(siteUrl, serverRelativeUrl, ct);

        public Task<string> CreateShortcutAsync(ShortcutInfo info, CancellationToken ct = default)
            => _inner.CreateShortcutAsync(info, ct);

        public Task RemoveShortcutAsync(string siteUrl, string shortcutUrl, CancellationToken ct = default)
            => _inner.RemoveShortcutAsync(siteUrl, shortcutUrl, ct);

        public Task<bool> UserHasAccessAsync(string siteUrl, string serverRelativeUrl, string userLogin, CancellationToken ct = default)
            => _inner.UserHasAccessAsync(siteUrl, serverRelativeUrl, userLogin, ct);

        public Task<IReadOnlyList<SharePointFileInfo>> ListFilesAsync(string siteUrl, string folderServerRelativeUrl, CancellationToken ct = default)
            => _inner.ListFilesAsync(siteUrl, folderServerRelativeUrl, ct);

        public Task<IReadOnlyList<SharePointAuditEntry>> QueryAuditEntriesAsync(string siteUrl, DateTime sinceUtc, DateTime untilUtc, int maxRows, CancellationToken ct = default)
            => _inner.QueryAuditEntriesAsync(siteUrl, sinceUtc, untilUtc, maxRows, ct);
    }

    private readonly string _spRoot;
    private readonly string _storeRoot;
    private readonly LocalFileSharePointGateway _gw;
    private readonly LocalArchiveStorage _store;
    private readonly TestClock _clock = new();

    private const string Site = "https://sp.contoso.local/sites/projectA";
    private const string Sru = "/sites/projectA/Shared Documents/a.zip";
    private const string Lib = "/sites/projectA/Shared Documents";
    private static readonly DateTime Mod = new(2024, 1, 1, 8, 0, 0, DateTimeKind.Utc);
    private readonly byte[] _content = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("archive-me-", 5000)));

    public ArchiveRestoreFlowTests()
    {
        _spRoot = Path.Combine(Path.GetTempPath(), "arcsp_" + Guid.NewGuid().ToString("N"));
        _storeRoot = Path.Combine(Path.GetTempPath(), "arcstore_" + Guid.NewGuid().ToString("N"));
        _gw = new LocalFileSharePointGateway(_spRoot);
        _store = new LocalArchiveStorage(_storeRoot);
    }

    private ArchiveWorkItem NewItem(string archiveId = "ARC-T-1") => new()
    {
        ArchiveId = archiveId, FarmId = "SP2019-FARM-01", SiteUrl = Site,
        ServerRelativeUrl = Sru, ListServerRelativeUrl = Lib, FileName = "a.zip",
        ExpectedLength = _content.Length, ExpectedModifiedUtc = Mod
    };

    private async Task<JobOutcome> ArchiveOnceAsync()
    {
        _gw.PutFile(Sru, _content, Mod);
        var runner = new ArchiveJobRunner(_gw, _store, _clock);
        return await runner.RunArchiveAsync(NewItem());
    }

    /// <summary>
    /// PRD v3 R8：保原名占位与源文件**同路径**——归档后该路径仍存在，但内容是占位标记；
    /// 用"内容是不是占位"替代旧断言"源文件不存在"。
    /// </summary>
    private async Task<bool> IsPlaceholderAtAsync(string serverRelativeUrl)
    {
        if (!await _gw.ExistsAsync(Site, serverRelativeUrl)) return false;
        using var stream = await _gw.OpenReadAsync(Site, serverRelativeUrl);
        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms);
        return ArchivePlaceholderPlan.TryParse(Encoding.UTF8.GetString(ms.ToArray()), out _);
    }

    [Fact]
    public async Task Archive_Success_WritesStorageManifestShortcut_DeletesSource()
    {
        var outcome = await ArchiveOnceAsync();
        var expectedSha = await StreamCopier.ComputeHashAsync(new MemoryStream(_content));

        Assert.True(outcome.Success);
        Assert.Equal(ArchiveItemStatus.Archived, outcome.NewStatus);
        Assert.Equal(expectedSha, outcome.Sha256);

        Assert.True(await _store.ExistsAsync("ARC-T-1"));
        var manifest = await _store.ReadManifestAsync("ARC-T-1");
        Assert.NotNull(manifest);
        Assert.Equal(expectedSha, manifest!.Sha256);
        Assert.Equal(Sru, manifest.OriginalServerRelativeUrl);
        Assert.Equal("Archived", manifest.Status);

        // PRD v3 R8：保原名占位与源文件同路径——路径仍存在，但内容是占位标记（真实内容在归档存储）
        Assert.True(await IsPlaceholderAtAsync(Sru));
        Assert.Equal(Sru, outcome.ShortcutUrl);
    }

    [Fact]
    public async Task Archive_PostCommitVerify_DetectsStorageCorruption()
    {
        const string archiveId = "ARC-CORRUPT-VERIFY";
        _gw.PutFile(Sru, _content, Mod);
        var storage = new CorruptingAfterCommitStorage(_store);
        var runner = new ArchiveJobRunner(_gw, storage, _clock, new ArchiveRunnerOptions { VerifyAfterCommit = true });

        var outcome = await runner.RunArchiveAsync(NewItem(archiveId));

        Assert.False(outcome.Success);
        Assert.Equal(ArchiveResultCode.HashMismatch, outcome.Code);
        Assert.True(await _gw.ExistsAsync(Site, Sru));
        Assert.False(await _store.ExistsAsync(archiveId));
    }

    [Fact]
    public async Task Archive_SourceDeleteFailure_KeepsStoredManifest_AndRerunCompletes()
    {
        const string archiveId = "ARC-DELETE-RETRY";
        _gw.PutFile(Sru, _content, Mod);
        var failingGateway = new DeleteFailingGateway(_gw);
        var runner = new ArchiveJobRunner(failingGateway, _store, _clock);

        var first = await runner.RunArchiveAsync(NewItem(archiveId));

        Assert.False(first.Success);
        Assert.Equal(ArchiveResultCode.SourceDeleteFailed, first.Code);
        Assert.True(await _gw.ExistsAsync(Site, Sru));
        Assert.True(await _store.ExistsAsync(archiveId));
        var stored = await _store.ReadManifestAsync(archiveId);
        Assert.NotNull(stored);
        Assert.Equal("Stored", stored!.Status);
        Assert.Null(stored.SourceDeletedAt);

        failingGateway.FailDeletes = false;
        var second = await runner.RunArchiveAsync(NewItem(archiveId));

        Assert.True(second.Success, second.Message);
        Assert.Equal(ArchiveResultCode.AlreadyProcessed, second.Code);
        Assert.True(await IsPlaceholderAtAsync(Sru));
        Assert.NotNull(second.ShortcutUrl);
        Assert.Equal(Sru, second.ShortcutUrl);
        var completed = await _store.ReadManifestAsync(archiveId);
        Assert.NotNull(completed);
        Assert.Equal("Archived", completed!.Status);
        Assert.NotNull(completed.SourceDeletedAt);
        Assert.Equal(second.ShortcutUrl, completed.ShortcutUrl);
    }

    [Fact]
    public async Task Archive_CanSkipPostCommitVerify_ForHighVolumeArchiveWindows()
    {
        const string archiveId = "ARC-CORRUPT-SKIP";
        _gw.PutFile(Sru, _content, Mod);
        var storage = new CorruptingAfterCommitStorage(_store);
        var runner = new ArchiveJobRunner(_gw, storage, _clock, new ArchiveRunnerOptions { VerifyAfterCommit = false });

        var outcome = await runner.RunArchiveAsync(NewItem(archiveId));

        Assert.True(outcome.Success, outcome.Message);
        Assert.Equal(ArchiveItemStatus.Archived, outcome.NewStatus);
        Assert.True(await IsPlaceholderAtAsync(Sru));
        Assert.Equal(Encoding.ASCII.GetBytes("corrupted"), await File.ReadAllBytesAsync(_store.GetStoragePath(archiveId)));
        var expectedSha = await StreamCopier.ComputeHashAsync(new MemoryStream(_content));
        Assert.Equal(expectedSha, outcome.Sha256);
    }

    [Fact]
    public async Task Archive_OfficeOpenShortcut_UsesOfficeProtocol()
    {
        const string docUrl = "/sites/projectA/Shared Documents/report.docx";
        var content = Encoding.UTF8.GetBytes("docx placeholder bytes");
        _gw.PutFile(docUrl, content, Mod);

        var runner = new ArchiveJobRunner(_gw, _store, _clock);
        var outcome = await runner.RunArchiveAsync(new ArchiveWorkItem
        {
            ArchiveId = "ARC-DOCX-1",
            FarmId = "SP2019-FARM-01",
            SiteUrl = Site,
            ServerRelativeUrl = docUrl,
            ListServerRelativeUrl = Lib,
            FileName = "report.docx",
            ExpectedLength = content.Length,
            ExpectedModifiedUtc = Mod,
            ShortcutMode = "OfficeOpen",
            PlaceholderMode = "OfficeOpen",     // 旧版 .url 快捷方式（显式指定才走兼容路径）
            OpenUrlBase = "https://monitor/api/archive/open"
        });

        Assert.True(outcome.Success);
        Assert.NotNull(outcome.ShortcutUrl);
        using var shortcut = await _gw.OpenReadAsync(Site, outcome.ShortcutUrl!);
        using var reader = new StreamReader(shortcut);
        var shortcutText = await reader.ReadToEndAsync();
        Assert.Contains("URL=ms-word:ofv%7Cu%7Chttps://monitor/api/archive/open/ARC-DOCX-1/report.docx", shortcutText);
    }

    [Fact]
    public async Task Archive_RealFeatureDocx_StoresExactBytes_AndCreatesOfficeOpenShortcut()
    {
        var samplePath = FindRepositoryFile(Path.Combine("docs", "功能介绍.docx"));
        Assert.True(File.Exists(samplePath), $"Missing Word sample: {samplePath}");

        const string archiveId = "ARC-FEATURE-DOCX-1";
        const string docUrl = "/sites/projectA/Shared Documents/功能介绍.docx";
        var content = await File.ReadAllBytesAsync(samplePath);
        _gw.PutFile(docUrl, content, Mod);

        var runner = new ArchiveJobRunner(_gw, _store, _clock);
        var outcome = await runner.RunArchiveAsync(new ArchiveWorkItem
        {
            ArchiveId = archiveId,
            FarmId = "SP2019-FARM-01",
            SiteUrl = Site,
            ServerRelativeUrl = docUrl,
            ListServerRelativeUrl = Lib,
            FileName = "功能介绍.docx",
            ExpectedLength = content.Length,
            ExpectedModifiedUtc = Mod,
            ShortcutMode = "OfficeOpen",
            PlaceholderMode = "OfficeOpen",     // 旧版 .url 快捷方式（显式指定才走兼容路径）
            OpenUrlBase = "https://monitor/api/archive/open"
        });

        Assert.True(outcome.Success, outcome.Message);
        Assert.Equal(ArchiveItemStatus.Archived, outcome.NewStatus);
        Assert.False(await _gw.ExistsAsync(Site, docUrl));   // 旧版 .url 模式：源路径释放，占位为 <原名>.url
        Assert.True(await _store.ExistsAsync(archiveId));
        Assert.Equal(content, await File.ReadAllBytesAsync(_store.GetStoragePath(archiveId)));

        var expectedSha = await StreamCopier.ComputeHashAsync(new MemoryStream(content));
        Assert.Equal(expectedSha, outcome.Sha256);

        Assert.NotNull(outcome.ShortcutUrl);
        using var shortcut = await _gw.OpenReadAsync(Site, outcome.ShortcutUrl!);
        using var reader = new StreamReader(shortcut);
        var shortcutText = await reader.ReadToEndAsync();
        Assert.Contains("URL=ms-word:ofv%7Cu%7Chttps://monitor/api/archive/open/ARC-FEATURE-DOCX-1/%E5%8A%9F%E8%83%BD%E4%BB%8B%E7%BB%8D.docx", shortcutText);
        Assert.Contains("; ArchiveId=ARC-FEATURE-DOCX-1", shortcutText);
    }

    [Fact]
    public async Task Archive_IsIdempotent()
    {
        await ArchiveOnceAsync();
        // 第二次执行同 archiveId，应识别为已处理，不重复归档
        var runner = new ArchiveJobRunner(_gw, _store, _clock);
        var second = await runner.RunArchiveAsync(NewItem());

        Assert.True(second.Success);
        Assert.Equal(ArchiveResultCode.AlreadyProcessed, second.Code);
    }

    [Fact]
    public async Task Archive_CheckedOutFile_FailsAndKeepsSource()
    {
        _gw.PutFile(Sru, _content, Mod);
        _gw.Configure(Sru, o => o.IsCheckedOut = true);
        var runner = new ArchiveJobRunner(_gw, _store, _clock);

        var outcome = await runner.RunArchiveAsync(NewItem());

        Assert.False(outcome.Success);
        Assert.Equal(ArchiveResultCode.FileLockedOrCheckedOut, outcome.Code);
        Assert.True(await _gw.ExistsAsync(Site, Sru));   // 源文件保留
        Assert.False(await _store.ExistsAsync("ARC-T-1")); // 未产生归档
    }

    [Fact]
    public async Task Archive_FileChanged_Fails()
    {
        _gw.PutFile(Sru, _content, Mod);
        var runner = new ArchiveJobRunner(_gw, _store, _clock);
        var item = NewItem();
        item.ExpectedLength = _content.Length + 999; // 与当前文件大小不一致

        var outcome = await runner.RunArchiveAsync(item);
        Assert.False(outcome.Success);
        Assert.Equal(ArchiveResultCode.FileChanged, outcome.Code);
        Assert.True(await _gw.ExistsAsync(Site, Sru));
    }

    [Fact]
    public async Task Restore_Success_WritesBackAndRemovesShortcut()
    {
        var archived = await ArchiveOnceAsync();
        var runner = new RestoreJobRunner(_gw, _store, _clock);
        var restore = new RestoreWorkItem
        {
            ArchiveId = "ARC-T-1", TargetSiteUrl = Site, TargetServerRelativeUrl = Sru,
            RequestedByLogin = "domain\\u1", ShortcutUrl = archived.ShortcutUrl, ConflictMode = ConflictMode.Rename
        };

        var outcome = await runner.RunRestoreAsync(restore);

        Assert.True(outcome.Success);
        Assert.Equal(ArchiveItemStatus.Restored, outcome.NewStatus);
        Assert.Equal(Sru, outcome.RestoredServerRelativeUrl); // 原路径空闲，直接还原

        Assert.True(await _gw.ExistsAsync(Site, Sru));
        using var read = await _gw.OpenReadAsync(Site, Sru);
        using var ms = new MemoryStream();
        await read.CopyToAsync(ms);
        Assert.Equal(_content, ms.ToArray());                       // 内容一致

        // PRD v3 R8：占位与源文件同路径——还原后该路径是真实内容（不再是占位）
        Assert.False(await IsPlaceholderAtAsync(Sru));
    }

    [Fact]
    public async Task Restore_PermissionDenied_Fails()
    {
        await ArchiveOnceAsync();
        _gw.DenyUser("domain\\bad");
        var runner = new RestoreJobRunner(_gw, _store, _clock);
        var outcome = await runner.RunRestoreAsync(new RestoreWorkItem
        {
            ArchiveId = "ARC-T-1", TargetSiteUrl = Site, TargetServerRelativeUrl = Sru, RequestedByLogin = "domain\\bad"
        });

        Assert.False(outcome.Success);
        Assert.Equal(ArchiveResultCode.PermissionDenied, outcome.Code);
    }

    [Fact]
    public async Task Restore_HashMismatch_BlocksRestore()
    {
        await ArchiveOnceAsync();
        // 模拟存储损坏：覆盖归档 .bin
        File.WriteAllBytes(_store.GetStoragePath("ARC-T-1"), Encoding.ASCII.GetBytes("corrupted"));

        var runner = new RestoreJobRunner(_gw, _store, _clock);
        var outcome = await runner.RunRestoreAsync(new RestoreWorkItem
        {
            ArchiveId = "ARC-T-1", TargetSiteUrl = Site, TargetServerRelativeUrl = Sru, RequestedByLogin = "domain\\u1"
        });

        Assert.False(outcome.Success);
        Assert.Equal(ArchiveResultCode.HashMismatch, outcome.Code);
    }

    [Fact]
    public async Task Restore_Conflict_Rename_CreatesRestoredCopy()
    {
        await ArchiveOnceAsync();
        // 还原前原路径又出现同名文件
        _gw.PutFile(Sru, Encoding.ASCII.GetBytes("a-newer-different-file"), _clock.UtcNow);

        var runner = new RestoreJobRunner(_gw, _store, _clock);
        var outcome = await runner.RunRestoreAsync(new RestoreWorkItem
        {
            ArchiveId = "ARC-T-1", TargetSiteUrl = Site, TargetServerRelativeUrl = Sru,
            RequestedByLogin = "domain\\u1", ConflictMode = ConflictMode.Rename
        });

        Assert.True(outcome.Success);
        Assert.Contains(".restored-", outcome.RestoredServerRelativeUrl);
        Assert.True(await _gw.ExistsAsync(Site, outcome.RestoredServerRelativeUrl!));
        Assert.True(await _gw.ExistsAsync(Site, Sru)); // 原文件保留
    }

    /// <summary>
    /// 现场缺陷回归（2026-09-23 真机实测）：归档后占位就在原路径上；如果有人在该路径**重新上传了同名新文件**，
    /// 还原原来只按"ShortcutUrl == 目标路径"就认定是自己的占位 → 直接把用户的新文件**静默覆盖**
    /// （实测把 5MB/6.5MB 的用户文件盖成 262KB 归档内容，连 conflictMode=Fail 都不生效）。
    /// 现在必须读文件头确认那确实是占位；不是占位就按冲突模式处理。
    /// </summary>
    [Fact]
    public async Task Restore_TargetReplacedByNewFile_RenameMode_KeepsUserFile()
    {
        var archived = await ArchiveOnceAsync();
        Assert.True(archived.Success);
        var shortcut = Sru;    // 保原名占位：shortcut 与原路径相同
        var userBytes = Encoding.ASCII.GetBytes("user-uploaded-new-version-" + new string('x', 200));
        _gw.PutFile(Sru, userBytes, _clock.UtcNow);

        var runner = new RestoreJobRunner(_gw, _store, _clock);
        var outcome = await runner.RunRestoreAsync(new RestoreWorkItem
        {
            ArchiveId = "ARC-T-1", TargetSiteUrl = Site, TargetServerRelativeUrl = Sru,
            RequestedByLogin = "domain\\u1", ShortcutUrl = shortcut, ConflictMode = ConflictMode.Rename
        });

        Assert.True(outcome.Success);
        Assert.Contains(".restored-", outcome.RestoredServerRelativeUrl);      // 还原到新名字
        using (var s = await _gw.OpenReadAsync(Site, Sru))
        using (var ms = new MemoryStream())
        {
            await s.CopyToAsync(ms);
            Assert.Equal(userBytes, ms.ToArray());                             // 用户文件**未被覆盖**
        }
    }

    [Fact]
    public async Task Restore_TargetReplacedByNewFile_FailMode_FailsWithTargetConflict()
    {
        await ArchiveOnceAsync();
        var shortcut = Sru;
        var userBytes = Encoding.ASCII.GetBytes("user-file-should-survive");
        _gw.PutFile(Sru, userBytes, _clock.UtcNow);

        var runner = new RestoreJobRunner(_gw, _store, _clock);
        var outcome = await runner.RunRestoreAsync(new RestoreWorkItem
        {
            ArchiveId = "ARC-T-1", TargetSiteUrl = Site, TargetServerRelativeUrl = Sru,
            RequestedByLogin = "domain\\u1", ShortcutUrl = shortcut, ConflictMode = ConflictMode.Fail
        });

        Assert.False(outcome.Success);
        Assert.Equal(ArchiveResultCode.TargetConflict, outcome.Code);
        using var s = await _gw.OpenReadAsync(Site, Sru);
        using var ms = new MemoryStream();
        await s.CopyToAsync(ms);
        Assert.Equal(userBytes, ms.ToArray());                                 // 用户文件原样保留
    }

    [Fact]
    public async Task Restore_OntoOwnPlaceholder_StillOverwritesInPlace()
    {
        await ArchiveOnceAsync();
        Assert.True(await IsPlaceholderAtAsync(Sru));

        var runner = new RestoreJobRunner(_gw, _store, _clock);
        var outcome = await runner.RunRestoreAsync(new RestoreWorkItem
        {
            ArchiveId = "ARC-T-1", TargetSiteUrl = Site, TargetServerRelativeUrl = Sru,
            RequestedByLogin = "domain\\u1", ShortcutUrl = Sru, ConflictMode = ConflictMode.Fail
        });

        // 目标确实是自己的占位 → 即使在 Fail 模式下也应当"原地覆盖还原"，不能改名也不能失败
        Assert.True(outcome.Success);
        Assert.Equal(Sru, outcome.RestoredServerRelativeUrl);
        Assert.False(await IsPlaceholderAtAsync(Sru));
    }

    /// <summary>
    /// 现场缺陷回归（2026-09-23 真机复现）：编辑写回更新了内容与中心记录，但没刷新归档清单（.json），
    /// 而还原校验原来**只认清单哈希** → 编辑过的归档文件还原稳定报 HashMismatch（改了却还原不回来）。
    /// 现在清单哈希与中心下发的 ExpectedSha256 **任一**与内容一致即通过。
    /// </summary>
    [Fact]
    public async Task Restore_StaleManifestButItemHashMatches_Succeeds()
    {
        var archived = await ArchiveOnceAsync();
        Assert.True(archived.Success);
        var actualSha = archived.Sha256!;

        // 模拟"编辑写回后清单没刷新"：清单里写一个过期的哈希
        await _store.WriteManifestAsync(new Manifest
        {
            ArchiveId = "ARC-T-1", Sha256 = new string('d', 64), Length = 1, Status = "Archived"
        });

        var runner = new RestoreJobRunner(_gw, _store, _clock);
        var outcome = await runner.RunRestoreAsync(new RestoreWorkItem
        {
            ArchiveId = "ARC-T-1", TargetSiteUrl = Site, TargetServerRelativeUrl = Sru,
            RequestedByLogin = "domain\\u1", ShortcutUrl = Sru,
            ConflictMode = ConflictMode.Rename, ExpectedSha256 = actualSha
        });

        Assert.True(outcome.Success);
        Assert.Equal(ArchiveItemStatus.Restored, outcome.NewStatus);
    }

    [Fact]
    public async Task Restore_BothHashesWrong_StillBlocks()
    {
        await ArchiveOnceAsync();
        await _store.WriteManifestAsync(new Manifest
        {
            ArchiveId = "ARC-T-1", Sha256 = new string('d', 64), Length = 1, Status = "Archived"
        });

        var runner = new RestoreJobRunner(_gw, _store, _clock);
        var outcome = await RunRestoreAsyncSafe(runner, new string('e', 64));

        Assert.False(outcome.Success);
        Assert.Equal(ArchiveResultCode.HashMismatch, outcome.Code);
    }

    private Task<JobOutcome> RunRestoreAsyncSafe(RestoreJobRunner runner, string expectedSha)
        => runner.RunRestoreAsync(new RestoreWorkItem
        {
            ArchiveId = "ARC-T-1", TargetSiteUrl = Site, TargetServerRelativeUrl = Sru,
            RequestedByLogin = "domain\\u1", ShortcutUrl = Sru,
            ConflictMode = ConflictMode.Rename, ExpectedSha256 = expectedSha
        });

    public void Dispose()
    {
        try { Directory.Delete(_spRoot, true); } catch { }
        try { Directory.Delete(_storeRoot, true); } catch { }
    }

    private static string FindRepositoryFile(string relativePath)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            var candidate = Path.Combine(dir.FullName, relativePath);
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }

        return Path.GetFullPath(relativePath);
    }
}
