using System.Text;
using Archive.Core.Models;
using Archive.Core.Storage;

namespace Archive.Core.Tests;

/// <summary>
/// 静态加密装饰器测试：验证密文落盘、明文往返一致、SHA256 校验不受影响。
/// </summary>
public class EncryptingStorageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "enc-" + Guid.NewGuid().ToString("N"));

    private EncryptingArchiveStorage Make(out LocalArchiveStorage inner)
    {
        inner = new LocalArchiveStorage(_root);
        var key = EncryptingArchiveStorage.DeriveKey(Convert.ToBase64String(new byte[32])); // 32 字节零密钥仅测试用
        return new EncryptingArchiveStorage(inner, key);
    }

    [Fact]
    public async Task EncryptDecrypt_RoundTrips_AndPersistsCiphertext()
    {
        var storage = Make(out var inner);
        var plain = Encoding.UTF8.GetBytes("机密归档内容-confidential archive payload-1234567890");

        using (var staging = await storage.OpenStagingWriteAsync("ARC-ENC-1"))
            await staging.WriteAsync(plain, 0, plain.Length);
        Assert.True(await storage.CommitAsync("ARC-ENC-1"));

        // 磁盘上的 .bin 应为密文（不等于明文，且至少含 16 字节 IV 头）
        var onDisk = await File.ReadAllBytesAsync(inner.GetStoragePath("ARC-ENC-1"));
        Assert.True(onDisk.Length >= plain.Length + 16);
        Assert.False(onDisk.Skip(16).Take(plain.Length).SequenceEqual(plain));

        // 通过装饰器读回应得到明文
        using var read = await storage.OpenReadAsync("ARC-ENC-1");
        using var ms = new MemoryStream();
        await read.CopyToAsync(ms);
        Assert.Equal(plain, ms.ToArray());
    }

    [Fact]
    public async Task PlaintextSha256_ConsistentAcrossWriteAndReread()
    {
        var storage = Make(out _);
        var plain = Encoding.ASCII.GetBytes("hello");

        string writeHash;
        using (var src = new MemoryStream(plain))
        using (var staging = await storage.OpenStagingWriteAsync("ARC-ENC-2"))
            writeHash = await StreamCopier.CopyAndHashAsync(src, staging, new ArchiveRunnerOptions { BufferSize = 4096 });
        await storage.CommitAsync("ARC-ENC-2");

        string reread;
        using (var stored = await storage.OpenReadAsync("ARC-ENC-2"))
            reread = await StreamCopier.ComputeHashAsync(stored);

        // 写入与重读对「明文」算的 SHA256 一致（"hello" 的标准值），加密对校验透明
        Assert.Equal("2cf24dba5fb0a30e26e83b2ac5b9e29e1b161e5c1fa7425e73043362938b9824", writeHash);
        Assert.Equal(writeHash, reread);
    }

    [Fact]
    public void DeriveKey_FromBase64_UsesExact32Bytes()
    {
        var raw = new byte[32];
        for (var i = 0; i < 32; i++) raw[i] = (byte)i;
        var key = EncryptingArchiveStorage.DeriveKey(Convert.ToBase64String(raw));
        Assert.Equal(raw, key);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
    }
}
