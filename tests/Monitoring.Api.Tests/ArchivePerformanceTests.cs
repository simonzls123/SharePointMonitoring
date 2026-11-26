using System.Diagnostics;
using System.Text;
using Archive.Core;
using Archive.Core.Abstractions;
using Archive.Core.Jobs;
using Archive.Core.Models;
using Archive.Core.SharePoint;
using Archive.Core.Storage;

namespace Monitoring.Api.Tests;

/// <summary>
/// 归档性能基线压测（设计文档 29.16.3 / A16）。
/// 验证：
///   - 大文件归档采用流式拷贝，内存不随文件大小线性增长
///   - 100MB 文件归档完整闭环（读 SP → SHA256 → NAS → 占位 → 删源）
///   - 限速 MaxBytesPerSecond 生效
///   - 记录吞吐 MB/s 作为基线
///
/// 注意：本类必须**独占运行**（`Collection("Performance")` + DisableParallelization）。
/// "内存增长 &lt; 25MB" 这类断言对**并发测试造成的 GC/分配**极其敏感——现场实测：全量并行跑时
/// 偶发失败（内存增长被别的测试的分配顶高），单独跑 100% 通过。这不是产品缺陷，是测量方法的噪声。
/// </summary>
[Collection("Performance")]
public sealed class ArchivePerformanceTests : IDisposable
{
    private readonly string _spRoot = Path.Combine(Path.GetTempPath(), "perf-sp-" + Guid.NewGuid().ToString("N"));
    private readonly string _storeRoot = Path.Combine(Path.GetTempPath(), "perf-store-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task LargeFileArchive_StreamsWithoutLinearMemoryGrowth()
    {
        // 100MB 文件压测：写入伪随机内容
        const long sizeBytes = 100L * 1024 * 1024;
        const string sru = "/sites/perf/Shared Documents/big-file.bin";
        const string site = "https://sp.contoso.local/sites/perf";

        var gw = new LocalFileSharePointGateway(_spRoot);
        var store = new LocalArchiveStorage(_storeRoot);

        // 写大文件
        var fullPath = Path.Combine(_spRoot, "sites", "perf", "Shared Documents", "big-file.bin");
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        using (var fs = new FileStream(fullPath, FileMode.Create, FileAccess.Write))
        {
            var buf = new byte[64 * 1024];
            new Random(42).NextBytes(buf);
            var remaining = sizeBytes;
            while (remaining > 0)
            {
                var n = (int)Math.Min(remaining, buf.Length);
                fs.Write(buf, 0, n);
                remaining -= n;
            }
        }

        var initialMemory = GC.GetTotalMemory(forceFullCollection: true);

        var runner = new ArchiveJobRunner(gw, store, new SystemClock(),
            new ArchiveRunnerOptions { BufferSize = 1024 * 1024, MaxBytesPerSecond = 0 });

        var info = await gw.GetFileInfoAsync(site, sru);
        var work = new ArchiveWorkItem
        {
            ArchiveId = "PERF-001", FarmId = "PERF-FARM", SiteUrl = site,
            ServerRelativeUrl = sru, ListServerRelativeUrl = "/sites/perf/Shared Documents",
            FileName = "big-file.bin",
            ExpectedLength = info!.Length,
            ExpectedModifiedUtc = info.ModifiedUtc
        };

        var sw = Stopwatch.StartNew();
        var outcome = await runner.RunArchiveAsync(work);
        sw.Stop();

        Assert.True(outcome.Success, $"Code={outcome.Code} Msg={outcome.Message}");
        Assert.Equal(ArchiveItemStatus.Archived, outcome.NewStatus);

        var peakMemory = GC.GetTotalMemory(forceFullCollection: false);
        var memoryGrowthMb = (peakMemory - initialMemory) / 1024d / 1024d;
        var throughputMbps = sizeBytes / 1024d / 1024d / sw.Elapsed.TotalSeconds;

        // 关键断言：内存增长不应接近文件大小(100MB),容忍 < 25MB
        // 这是「流式」的核心证据：StreamCopier 用 1MB 缓冲循环，全程内存 ~= buffer + 少量开销
        Assert.True(memoryGrowthMb < 25,
            $"内存增长 {memoryGrowthMb:F2} MB 接近文件大小 100MB,流式拷贝可能失效");

        Console.WriteLine($"=== 归档性能基线（PerformanceTest） ===");
        Console.WriteLine($"文件大小:    {sizeBytes / 1024 / 1024} MB");
        Console.WriteLine($"耗时:        {sw.Elapsed.TotalSeconds:F2} s");
        Console.WriteLine($"吞吐:        {throughputMbps:F2} MB/s");
        Console.WriteLine($"内存增长:    {memoryGrowthMb:F2} MB（< 25MB 视为流式正常）");
        Console.WriteLine($"SHA256:      {outcome.Sha256}");
    }

    [Fact]
    public async Task ThrottleEnforcesMaxBytesPerSecond()
    {
        // 4MB 文件、限速 2MB/s,应耗时约 2 秒（容差到 2.5s）
        const int sizeBytes = 4 * 1024 * 1024;
        const string sru = "/sites/perf/Shared Documents/throttle.bin";
        const string site = "https://sp.contoso.local/sites/perf";

        var gw = new LocalFileSharePointGateway(_spRoot);
        var store = new LocalArchiveStorage(_storeRoot);

        var path = Path.Combine(_spRoot, "sites", "perf", "Shared Documents", "throttle.bin");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var data = new byte[sizeBytes];
        new Random(7).NextBytes(data);
        File.WriteAllBytes(path, data);

        var runner = new ArchiveJobRunner(gw, store, new SystemClock(),
            new ArchiveRunnerOptions { BufferSize = 64 * 1024, MaxBytesPerSecond = 2 * 1024 * 1024 });

        var info = await gw.GetFileInfoAsync(site, sru);
        var work = new ArchiveWorkItem
        {
            ArchiveId = "PERF-002", FarmId = "PERF", SiteUrl = site,
            ServerRelativeUrl = sru, ListServerRelativeUrl = "/sites/perf/Shared Documents",
            FileName = "throttle.bin",
            ExpectedLength = info!.Length,
            ExpectedModifiedUtc = info.ModifiedUtc
        };

        var sw = Stopwatch.StartNew();
        var outcome = await runner.RunArchiveAsync(work);
        sw.Stop();

        Assert.True(outcome.Success);
        // 4MB / 2MB/s ≈ 2 秒; 写两次(staging + 校验回读)所以约 3-4 秒；下限至少 1.5s
        Assert.True(sw.Elapsed.TotalSeconds >= 1.5,
            $"限速未生效,耗时 {sw.Elapsed.TotalSeconds:F2}s 应 >= 1.5s");
        Console.WriteLine($"限速 2MB/s,4MB 文件耗时 {sw.Elapsed.TotalSeconds:F2}s");
    }

    public void Dispose()
    {
        try { Directory.Delete(_spRoot, true); } catch { }
        try { Directory.Delete(_storeRoot, true); } catch { }
    }
}
