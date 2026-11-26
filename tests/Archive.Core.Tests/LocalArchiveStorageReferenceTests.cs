using System.Text;
using Archive.Core.Storage;

namespace Archive.Core.Tests;

public sealed class LocalArchiveStorageReferenceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "arcstore_ref_" + Guid.NewGuid().ToString("N"));
    private readonly LocalArchiveStorage _storage;

    public LocalArchiveStorageReferenceTests()
    {
        _storage = new LocalArchiveStorage(_root);
    }

    [Fact]
    public async Task RegisterExplicitPath_ResolvesRefLocatedInLegacyRoot_ToCanonicalContent()
    {
        // 现场真实拓扑（2026-09-23 实测）：去重项的 .ref 与 canonical 的 .bin 都在**旧根**，
        // 当前根里什么都没有；中心下发 item.storagePath(=.ref) + dedupCanonicalStoragePath(=.bin)。
        // 只登记 canonical 不够 —— 解析器原先只在"当前根的目录树"里找 .ref，引用链永远走不到 canonical。
        const string canonicalId = "ARC-LEGACY2-CANON";
        const string duplicateId = "ARC-LEGACY2-DUP";
        var bytes = Encoding.UTF8.GetBytes("legacy ref chain content");
        var legacyRoot = Path.Combine(Path.GetTempPath(), "arclegacy2_" + Guid.NewGuid().ToString("N"));
        try
        {
            var legacy = new LocalArchiveStorage(legacyRoot);
            await using (var s = await legacy.OpenStagingWriteAsync(canonicalId)) await s.WriteAsync(bytes);
            Assert.True(await legacy.CommitAsync(canonicalId));
            await using (var s = await legacy.OpenStagingWriteAsync(duplicateId)) await s.WriteAsync(Encoding.UTF8.GetBytes("dup"));
            Assert.True(await legacy.CommitAsync(duplicateId));
            Assert.True(await legacy.ReferenceContentAsync(duplicateId, canonicalId));
            var legacyRef = legacy.GetStoragePath(duplicateId);
            var legacyCanonicalBin = legacy.GetStoragePath(canonicalId);
            Assert.EndsWith(".ref", legacyRef, StringComparison.OrdinalIgnoreCase);

            // 新根：什么都看不到（现场失败态）
            var fresh = new LocalArchiveStorage(_root);
            Assert.False(await fresh.ExistsAsync(duplicateId));

            // 按"中心下发的记录路径"登记（.ref + canonical .bin）后必须能读出 canonical 内容
            fresh.RegisterExplicitPath(duplicateId, legacyRef, legacy.GetManifestPath(duplicateId));
            fresh.RegisterExplicitPath(canonicalId, legacyCanonicalBin, legacy.GetManifestPath(canonicalId));
            Assert.True(await fresh.ExistsAsync(duplicateId));
            using var read = await fresh.OpenReadAsync(duplicateId);
            using var ms = new MemoryStream();
            await read.CopyToAsync(ms);
            Assert.Equal(bytes, ms.ToArray());
        }
        finally
        {
            try { Directory.Delete(legacyRoot, true); } catch { }
        }
    }

    [Fact]
    public async Task RegisterExplicitPath_IgnoresRefFile_SoDedupItemStillResolvesCanonicalBytes()
    {
        // 现场缺陷（2026-09-23，本轮修复自身引入的）：去重条目的 storage_path 指向 **.ref** 文件。
        // 如果把它当"内容路径"登记，还原时算的是 .ref（26 字节）的哈希 → 与登记 SHA 不符 →
        // 稳定报 HashMismatch（"归档文件校验失败，阻止还原"），把正常文件挡在门外。
        const string canonicalId = "ARC-DEDUP-CANON";
        const string duplicateId = "ARC-DEDUP-ITEM";
        var bytes = Encoding.UTF8.GetBytes("dedup canonical content");

        await WriteAndCommitAsync(canonicalId, bytes);
        await WriteAndCommitAsync(duplicateId, Encoding.UTF8.GetBytes("will be replaced by ref"));
        Assert.True(await _storage.ReferenceContentAsync(duplicateId, canonicalId));
        var refPath = _storage.GetStoragePath(duplicateId);
        Assert.EndsWith(".ref", refPath, StringComparison.OrdinalIgnoreCase);

        // 模拟"中心下发记录路径"：内容路径给的是 .ref（错误用法），manifest 正常
        var fresh = new LocalArchiveStorage(_root);
        fresh.RegisterExplicitPath(duplicateId, refPath, _storage.GetManifestPath(duplicateId));

        using var read = await fresh.OpenReadAsync(duplicateId);
        using var ms = new MemoryStream();
        await read.CopyToAsync(ms);
        Assert.Equal(bytes, ms.ToArray());   // 必须仍然是 canonical 的真内容，而不是 .ref 那 26 字节
    }

    [Fact]
    public async Task RegisterExplicitPath_ReadsContentFromRecordedPath_AfterStorageRootChanged()
    {
        // 现场缺陷（2026-09-23）：存储根从 C:\SharePointMonitoring\Archive 换到共享 UNC 之后，
        // 老归档的内容还在旧根里；没有配 StorageRootFallbacks 的 Agent 按"当前根"重算路径 → 找不到内容，
        // 还原直接报 FileNotFound（实测连错 3 次，靠另一台配了 fallback 的 Agent 才补上）。
        // 修复：中心把条目**当初写入的绝对路径**随 claim 下发，Agent 注册后优先按它读。
        const string canonicalId = "ARC-LEGACY-CANON";
        var bytes = Encoding.UTF8.GetBytes("legacy root content");

        // ① 用"旧根"写入并生成一个去重引用（模拟历史数据）
        var legacyRoot = Path.Combine(Path.GetTempPath(), "arclegacy_" + Guid.NewGuid().ToString("N"));
        try
        {
            var legacy = new LocalArchiveStorage(legacyRoot);
            await using (var s = await legacy.OpenStagingWriteAsync(canonicalId)) await s.WriteAsync(bytes);
            Assert.True(await legacy.CommitAsync(canonicalId));
            var legacyCanonicalBin = legacy.GetStoragePath(canonicalId);
            Assert.True(File.Exists(legacyCanonicalBin));

            // ② 新根（没有 fallback）看不到旧内容 —— 这正是现场失败态
            var fresh = new LocalArchiveStorage(_root);
            Assert.False(await fresh.ExistsAsync(canonicalId));

            // ③ 注册"记录路径"后即可读到（Agent 收到中心下发的 storagePath 时走这条）
            fresh.RegisterExplicitPath(canonicalId, legacyCanonicalBin);
            Assert.True(await fresh.ExistsAsync(canonicalId));
            using var read = await fresh.OpenReadAsync(canonicalId);
            using var ms = new MemoryStream();
            await read.CopyToAsync(ms);
            Assert.Equal(bytes, ms.ToArray());
        }
        finally
        {
            try { Directory.Delete(legacyRoot, true); } catch { }
        }
    }

    [Fact]
    public async Task ReferenceContent_UsesShardedRef_AndReadsCanonicalBytes()
    {
        const string canonicalId = "ARC-STORAGE-A";
        const string duplicateId = "ARC-STORAGE-B";
        var bytes = Encoding.UTF8.GetBytes("same content bytes");

        await WriteAndCommitAsync(canonicalId, bytes);
        await WriteAndCommitAsync(duplicateId, Encoding.UTF8.GetBytes("duplicate copy to remove"));

        var duplicateBin = _storage.GetStoragePath(duplicateId);
        Assert.EndsWith(".bin", duplicateBin, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(duplicateBin));

        var referenced = await _storage.ReferenceContentAsync(duplicateId, canonicalId);

        Assert.True(referenced);
        Assert.True(await _storage.ExistsAsync(canonicalId));
        Assert.True(await _storage.ExistsAsync(duplicateId));
        Assert.False(File.Exists(duplicateBin));
        Assert.EndsWith(".ref", _storage.GetStoragePath(duplicateId), StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(Path.Combine(_root, canonicalId + ".bin")));
        Assert.True(Directory.EnumerateFiles(_root, canonicalId + ".bin", SearchOption.AllDirectories).Any());
        Assert.True(Directory.EnumerateFiles(_root, duplicateId + ".ref", SearchOption.AllDirectories).Any());

        using var read = await _storage.OpenReadAsync(duplicateId);
        using var ms = new MemoryStream();
        await read.CopyToAsync(ms);
        Assert.Equal(bytes, ms.ToArray());

        await _storage.DeleteAsync(duplicateId);

        Assert.True(await _storage.ExistsAsync(canonicalId));
        Assert.False(await _storage.ExistsAsync(duplicateId));
    }

    private async Task WriteAndCommitAsync(string archiveId, byte[] bytes)
    {
        await using (var staging = await _storage.OpenStagingWriteAsync(archiveId))
        {
            await staging.WriteAsync(bytes);
        }

        Assert.True(await _storage.CommitAsync(archiveId));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }
}
