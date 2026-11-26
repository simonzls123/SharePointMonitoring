namespace Monitoring.SqlCollector.Collectors;

/// <summary>文件 I/O 采样（来自 sys.dm_io_virtual_file_stats，累计值）。</summary>
public readonly record struct FileIoSample(
    string? DatabaseName, string FileType, string PhysicalName,
    long NumReads, long IoStallReadMs, long NumWrites, long IoStallWriteMs, long SizeOnDiskBytes);

/// <summary>计算得到的文件 I/O 延迟。</summary>
public readonly record struct FileIoLatency(
    string? DatabaseName, string FileType, string PhysicalName,
    double ReadLatencyMs, double WriteLatencyMs, long SizeOnDiskBytes, bool ResetDetected);

/// <summary>
/// 文件 I/O 延迟计算（设计文档 7.3.9）。
/// read_latency = Δio_stall_read_ms / Δnum_of_reads；write 同理。
/// 累计值变小判定为 SQL 重启/重置，延迟按 0 处理并标记。
/// </summary>
public sealed class FileIoLatencyCalculator
{
    public IReadOnlyList<FileIoLatency> Compute(
        IEnumerable<FileIoSample> current, IReadOnlyDictionary<string, FileIoSample>? previous)
    {
        var results = new List<FileIoLatency>();
        foreach (var cur in current)
        {
            double readLat = 0, writeLat = 0;
            var reset = false;

            if (previous != null && previous.TryGetValue(cur.PhysicalName, out var prev))
            {
                if (cur.NumReads < prev.NumReads || cur.NumWrites < prev.NumWrites)
                {
                    reset = true; // 计数器重置
                }
                else
                {
                    var dReads = cur.NumReads - prev.NumReads;
                    var dReadStall = cur.IoStallReadMs - prev.IoStallReadMs;
                    readLat = dReads > 0 ? (double)dReadStall / dReads : 0;

                    var dWrites = cur.NumWrites - prev.NumWrites;
                    var dWriteStall = cur.IoStallWriteMs - prev.IoStallWriteMs;
                    writeLat = dWrites > 0 ? (double)dWriteStall / dWrites : 0;
                }
            }

            results.Add(new FileIoLatency(cur.DatabaseName, cur.FileType, cur.PhysicalName,
                Math.Round(readLat, 2), Math.Round(writeLat, 2), cur.SizeOnDiskBytes, reset));
        }
        return results;
    }
}
