using System.Diagnostics;
using System.Security.Cryptography;
using Archive.Core.Models;

namespace Archive.Core.Storage;

/// <summary>
/// 流式拷贝 + SHA256 计算 + 可配置限速。对应设计文档 29.16.2「流式读写，内存不随文件大小线性增长」。
/// 单次只在缓冲区中保留一个 block，全程边读边写边算哈希。
/// </summary>
public static class StreamCopier
{
    public static async Task<string> CopyAndHashAsync(Stream source, Stream destination,
        ArchiveRunnerOptions? options = null, CancellationToken ct = default)
    {
        options ??= ArchiveRunnerOptions.Default;
        if (source is null) throw new ArgumentNullException(nameof(source));
        if (destination is null) throw new ArgumentNullException(nameof(destination));

        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[Math.Max(4096, options.BufferSize)];
        long total = 0;
        long lastProgress = 0;
        var sw = Stopwatch.StartNew();

        int read;
        while ((read = await source.ReadAsync(buffer, 0, buffer.Length, ct).ConfigureAwait(false)) > 0)
        {
            await destination.WriteAsync(buffer, 0, read, ct).ConfigureAwait(false);
            hasher.AppendData(buffer, 0, read);
            total += read;
            if (options.ProgressReporter != null
                && options.ProgressIntervalBytes > 0
                && total - lastProgress >= options.ProgressIntervalBytes)
            {
                await options.ProgressReporter(total, ct).ConfigureAwait(false);
                lastProgress = total;
            }
            await ThrottleAsync(options.MaxBytesPerSecond, total, sw, ct).ConfigureAwait(false);
        }

        await destination.FlushAsync(ct).ConfigureAwait(false);
        if (options.ProgressReporter != null && total != lastProgress)
            await options.ProgressReporter(total, ct).ConfigureAwait(false);
        return ToHex(hasher.GetHashAndReset());
    }

    /// <summary>计算流的 SHA256（用于归档后校验）。</summary>
    public static async Task<string> ComputeHashAsync(Stream source, int bufferSize = 1024 * 1024, CancellationToken ct = default)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[Math.Max(4096, bufferSize)];
        int read;
        while ((read = await source.ReadAsync(buffer, 0, buffer.Length, ct).ConfigureAwait(false)) > 0)
            hasher.AppendData(buffer, 0, read);
        return ToHex(hasher.GetHashAndReset());
    }

    private static async Task ThrottleAsync(long maxBytesPerSecond, long bytesSoFar, Stopwatch sw, CancellationToken ct)
    {
        if (maxBytesPerSecond <= 0) return;
        var expectedSeconds = (double)bytesSoFar / maxBytesPerSecond;
        var actualSeconds = sw.Elapsed.TotalSeconds;
        var delay = expectedSeconds - actualSeconds;
        if (delay > 0.001)
            await Task.Delay(TimeSpan.FromSeconds(delay), ct).ConfigureAwait(false);
    }

    private static string ToHex(byte[] bytes)
    {
        var c = new char[bytes.Length * 2];
        const string hex = "0123456789abcdef";
        for (var i = 0; i < bytes.Length; i++)
        {
            c[i * 2] = hex[bytes[i] >> 4];
            c[i * 2 + 1] = hex[bytes[i] & 0xF];
        }
        return new string(c);
    }
}
