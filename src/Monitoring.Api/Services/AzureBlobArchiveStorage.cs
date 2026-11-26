using Archive.Core.Abstractions;
using Archive.Core.Models;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using System.Security.Cryptography;
using System.Text;

namespace Monitoring.Api.Services;

/// <summary>
/// Azure Blob 归档存储后端（对标 AvePoint Cloud Archiving）。
/// 每个 archiveId 对应 blob：{id}.bin（正文）、{id}.json（Manifest）、{id}.staging（临时）。
/// 先写 .staging，校验通过后 Commit 复制为 .bin 并删除 staging，保证「校验前无正式归档」。
/// 与本地实现语义一致，可被 EncryptingArchiveStorage 透明包裹做静态加密。
/// 注：分层存储（冷/归档层）通过 Blob 访问层设置，本实现写入后可由账户生命周期策略下沉到 Archive Tier。
/// </summary>
public sealed class AzureBlobArchiveStorage : IArchiveStorage
{
    private readonly BlobContainerClient _container;

    public AzureBlobArchiveStorage(string connectionString, string containerName)
    {
        _container = new BlobContainerClient(connectionString, containerName);
        _container.CreateIfNotExists();
    }

    private BlobClient Bin(string id) => _container.GetBlobClient(Key(id, ".bin"));
    private BlobClient Manifest(string id) => _container.GetBlobClient(Key(id, ".json"));
    private BlobClient Staging(string id) => _container.GetBlobClient(Key(id, ".staging"));
    private BlobClient Ref(string id) => _container.GetBlobClient(Key(id, ".ref"));

    public string GetStoragePath(string archiveId)
    {
        try { if (Ref(archiveId).Exists().Value) return Ref(archiveId).Uri.ToString(); }
        catch { }
        return Bin(archiveId).Uri.ToString();
    }
    public string GetManifestPath(string archiveId) => Manifest(archiveId).Uri.ToString();

    public async Task<Stream> OpenStagingWriteAsync(string archiveId, CancellationToken ct = default)
        => await Staging(archiveId).OpenWriteAsync(overwrite: true, cancellationToken: ct).ConfigureAwait(false);

    public async Task<bool> CommitAsync(string archiveId, CancellationToken ct = default)
    {
        var staging = Staging(archiveId);
        if (!await staging.ExistsAsync(ct).ConfigureAwait(false)) return false;

        var bin = Bin(archiveId);
        // 服务端复制 staging -> bin，再删 staging（避免下载回传）
        var copy = await bin.StartCopyFromUriAsync(staging.Uri, cancellationToken: ct).ConfigureAwait(false);
        await copy.WaitForCompletionAsync(ct).ConfigureAwait(false);
        await staging.DeleteIfExistsAsync(cancellationToken: ct).ConfigureAwait(false);
        await Ref(archiveId).DeleteIfExistsAsync(cancellationToken: ct).ConfigureAwait(false);
        return true;
    }

    public async Task<Stream> OpenReadAsync(string archiveId, CancellationToken ct = default)
        => await ResolveContentBlobAsync(archiveId, ct).ConfigureAwait(false);

    public async Task WriteManifestAsync(Manifest manifest, CancellationToken ct = default)
    {
        manifest.StoragePath = GetStoragePath(manifest.ArchiveId);
        manifest.MetadataPath = GetManifestPath(manifest.ArchiveId);
        var bytes = System.Text.Encoding.UTF8.GetBytes(manifest.ToJson());
        using var ms = new MemoryStream(bytes);
        await Manifest(manifest.ArchiveId).UploadAsync(ms, overwrite: true, cancellationToken: ct).ConfigureAwait(false);
    }

    public async Task<Manifest?> ReadManifestAsync(string archiveId, CancellationToken ct = default)
    {
        var blob = Manifest(archiveId);
        if (!await blob.ExistsAsync(ct).ConfigureAwait(false)) return null;
        var resp = await blob.DownloadContentAsync(ct).ConfigureAwait(false);
        return global::Archive.Core.Models.Manifest.FromJson(resp.Value.Content.ToString());
    }

    public async Task<bool> ExistsAsync(string archiveId, CancellationToken ct = default)
        => await ExistsContentAsync(archiveId, ct).ConfigureAwait(false);

    public async Task DeleteAsync(string archiveId, CancellationToken ct = default)
    {
        await Bin(archiveId).DeleteIfExistsAsync(cancellationToken: ct).ConfigureAwait(false);
        await Manifest(archiveId).DeleteIfExistsAsync(cancellationToken: ct).ConfigureAwait(false);
        await Staging(archiveId).DeleteIfExistsAsync(cancellationToken: ct).ConfigureAwait(false);
        await Ref(archiveId).DeleteIfExistsAsync(cancellationToken: ct).ConfigureAwait(false);
    }

    public async Task<bool> ReferenceContentAsync(string archiveId, string canonicalArchiveId, CancellationToken ct = default)
    {
        if (string.Equals(archiveId, canonicalArchiveId, StringComparison.OrdinalIgnoreCase)) return true;
        if (!await ExistsContentAsync(canonicalArchiveId, ct).ConfigureAwait(false)) return false;

        await Bin(archiveId).DeleteIfExistsAsync(cancellationToken: ct).ConfigureAwait(false);
        await Staging(archiveId).DeleteIfExistsAsync(cancellationToken: ct).ConfigureAwait(false);
        using var ms = new MemoryStream(Encoding.UTF8.GetBytes(canonicalArchiveId));
        await Ref(archiveId).UploadAsync(ms, overwrite: true, cancellationToken: ct).ConfigureAwait(false);
        return true;
    }

    public async Task<bool> IsAvailableAsync(CancellationToken ct = default)
    {
        try { return await _container.ExistsAsync(ct).ConfigureAwait(false); }
        catch { return false; }
    }

    private async Task<Stream> ResolveContentBlobAsync(string archiveId, CancellationToken ct)
    {
        var blob = await ResolveContentBlobClientAsync(archiveId, new HashSet<string>(StringComparer.OrdinalIgnoreCase), ct).ConfigureAwait(false);
        if (blob == null) throw new FileNotFoundException("Archive content not found", archiveId);
        return await blob.OpenReadAsync(cancellationToken: ct).ConfigureAwait(false);
    }

    private async Task<bool> ExistsContentAsync(string archiveId, CancellationToken ct)
        => await ResolveContentBlobClientAsync(archiveId, new HashSet<string>(StringComparer.OrdinalIgnoreCase), ct).ConfigureAwait(false) != null;

    private async Task<BlobClient?> ResolveContentBlobClientAsync(string archiveId, HashSet<string> seen, CancellationToken ct)
    {
        if (!seen.Add(archiveId)) throw new InvalidDataException("Archive content reference cycle: " + archiveId);

        var bin = Bin(archiveId);
        if (await bin.ExistsAsync(ct).ConfigureAwait(false)) return bin;

        var reference = Ref(archiveId);
        if (await reference.ExistsAsync(ct).ConfigureAwait(false))
        {
            var content = await reference.DownloadContentAsync(ct).ConfigureAwait(false);
            var canonical = content.Value.Content.ToString().Trim();
            if (!string.IsNullOrEmpty(canonical))
                return await ResolveContentBlobClientAsync(canonical, seen, ct).ConfigureAwait(false);
        }

        return null;
    }

    private static string Key(string archiveId, string suffix)
    {
        var bucket = BucketOf(archiveId);
        return $"{bucket.Substring(0, 2)}/{bucket.Substring(2, 2)}/{SafeId(archiveId)}{suffix}";
    }

    private static string BucketOf(string archiveId)
    {
        using var sha = SHA256.Create();
        var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(archiveId ?? string.Empty));
        return BitConverter.ToString(hash, 0, 4).Replace("-", string.Empty).ToLowerInvariant();
    }

    private static string SafeId(string archiveId)
    {
        var safe = archiveId ?? string.Empty;
        foreach (var c in Path.GetInvalidFileNameChars())
            safe = safe.Replace(c, '_');
        return safe;
    }
}
