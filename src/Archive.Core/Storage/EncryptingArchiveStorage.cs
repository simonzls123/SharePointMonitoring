using System.Security.Cryptography;
using Archive.Core.Abstractions;
using Archive.Core.Models;

namespace Archive.Core.Storage;

/// <summary>
/// 归档静态加密装饰器（对标 Enterprise Vault/Metalogix 的 AES 静态加密）。
/// 透明加解密：写入 staging 时用 AES-256-CBC 加密（每文件随机 IV，写在 .bin 头部 16 字节），
/// 读取时解密。因加解密发生在流边界，归档流程对「明文」计算的 SHA256 在写入与重读时一致，
/// 校验逻辑完全不受影响（StreamCopier 始终处理明文）。
/// Manifest 仍为明文（仅元数据，不含正文）；正文 .bin 落盘即密文。
/// </summary>
public sealed class EncryptingArchiveStorage : IArchiveStorage
{
    private const int IvSize = 16;
    private readonly IArchiveStorage _inner;
    private readonly byte[] _key; // 32 字节 = AES-256

    public EncryptingArchiveStorage(IArchiveStorage inner, byte[] key)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        if (key is null || key.Length != 32)
            throw new ArgumentException("AES-256 需要 32 字节密钥", nameof(key));
        _key = key;
    }

    /// <summary>从 base64 密钥或口令（PBKDF2 派生）构造 32 字节密钥。</summary>
    public static byte[] DeriveKey(string keyOrPassphrase)
    {
        try
        {
            var bytes = Convert.FromBase64String(keyOrPassphrase);
            if (bytes.Length == 32) return bytes;
        }
        catch (FormatException) { /* 非 base64，按口令派生 */ }

        // 固定盐 + PBKDF2（netstandard2.0 下默认 SHA1）：同一口令稳定派生同一密钥（便于跨进程解密）。
        // 生产建议直接配置 32 字节 base64 密钥（走上面的分支），避免依赖口令派生强度。
        using var kdf = new Rfc2898DeriveBytes(keyOrPassphrase,
            System.Text.Encoding.UTF8.GetBytes("sp2019-archive-kdf-salt"), 100_000);
        return kdf.GetBytes(32);
    }

    public async Task<Stream> OpenStagingWriteAsync(string archiveId, CancellationToken ct = default)
    {
        var underlying = await _inner.OpenStagingWriteAsync(archiveId, ct).ConfigureAwait(false);
        using var aes = Aes.Create();
        aes.KeySize = 256;
        aes.Key = _key;
        aes.GenerateIV();
        // .bin 头部写明文 IV（netstandard2.0：数组重载）
        await underlying.WriteAsync(aes.IV, 0, IvSize, ct).ConfigureAwait(false);
        var encryptor = aes.CreateEncryptor();
        // 不传 leaveOpen：关闭 CryptoStream 时刷新最后分组并连带关闭底层流（正是归档流程所需）
        return new CryptoStream(underlying, encryptor, CryptoStreamMode.Write);
    }

    public async Task<Stream> OpenReadAsync(string archiveId, CancellationToken ct = default)
    {
        var underlying = await _inner.OpenReadAsync(archiveId, ct).ConfigureAwait(false);
        var iv = new byte[IvSize];
        var read = 0;
        while (read < IvSize)
        {
            var n = await underlying.ReadAsync(iv, read, IvSize - read, ct).ConfigureAwait(false);
            if (n == 0) throw new InvalidDataException("归档文件头部 IV 不完整，无法解密");
            read += n;
        }
        var aes = Aes.Create();
        aes.KeySize = 256;
        aes.Key = _key;
        aes.IV = iv;
        var decryptor = aes.CreateDecryptor();
        return new CryptoStream(underlying, decryptor, CryptoStreamMode.Read);
    }

    // —— 其余操作透传（密文/元数据无需感知加密）——
    public Task<bool> CommitAsync(string archiveId, CancellationToken ct = default) => _inner.CommitAsync(archiveId, ct);
    public Task WriteManifestAsync(Manifest manifest, CancellationToken ct = default) => _inner.WriteManifestAsync(manifest, ct);
    public Task<Manifest?> ReadManifestAsync(string archiveId, CancellationToken ct = default) => _inner.ReadManifestAsync(archiveId, ct);
    public Task<bool> ExistsAsync(string archiveId, CancellationToken ct = default) => _inner.ExistsAsync(archiveId, ct);
    public Task DeleteAsync(string archiveId, CancellationToken ct = default) => _inner.DeleteAsync(archiveId, ct);
    public Task<bool> ReferenceContentAsync(string archiveId, string canonicalArchiveId, CancellationToken ct = default) => _inner.ReferenceContentAsync(archiveId, canonicalArchiveId, ct);
    public string GetStoragePath(string archiveId) => _inner.GetStoragePath(archiveId);
    public string GetManifestPath(string archiveId) => _inner.GetManifestPath(archiveId);
    public Task<bool> IsAvailableAsync(CancellationToken ct = default) => _inner.IsAvailableAsync(ct);
}
