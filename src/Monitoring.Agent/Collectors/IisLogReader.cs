using System.Text;

namespace Monitoring.Agent.Collectors;

/// <summary>IIS 日志读取游标（设计文档 7.1.3）。</summary>
public sealed class IisLogCursor
{
    public string LogFile { get; set; } = string.Empty;
    /// <summary>文件代次（AC-11 修复）：文件被清空重建/轮转后递增，参与 batchId 幂等键，
    /// 避免同路径同字节区间的新旧批次在中心幂等去重时互相吞并。</summary>
    public long Generation { get; set; }
    public long Position { get; set; }
    public string? LastLineHash { get; set; }
    public DateTime LastReadUtc { get; set; }
    /// <summary>最近一条成功解析的请求时间，用于估算游标延迟。</summary>
    public DateTime? LastRecordUtc { get; set; }
}

/// <summary>单批读取结果。</summary>
public sealed class IisLogReadResult
{
    public List<string> Lines { get; } = new();
    public long BytesConsumed { get; set; }
    public long NewPosition { get; set; }
    public long FileLength { get; set; }
    public bool RotationDetected { get; set; }
}

/// <summary>
/// IIS 日志流式增量读取器（设计文档 7.1.3）。
/// 从上次 position 继续按行读取，FileShare.ReadWrite 允许 IIS 同时写；绝不一次性加载整个文件。
/// 精确按字节扫描换行，游标推进准确（正确处理 BOM、CRLF）；未以换行结尾的部分行不消费，留待下次。
/// position 超过文件长度时判定为轮转/清理并从头读取。
/// </summary>
public sealed class IisLogReader
{
    private const int ChunkSize = 64 * 1024;

    public IisLogReadResult ReadBatch(string path, long startPosition, int maxLines)
    {
        var result = new IisLogReadResult();

        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, bufferSize: 1024 * 1024, useAsync: false);

        result.FileLength = fs.Length;

        var pos = startPosition;
        if (pos > fs.Length)
        {
            pos = 0;
            result.RotationDetected = true;
        }

        fs.Seek(pos, SeekOrigin.Begin);

        var buffer = new byte[ChunkSize];
        var lineBuffer = new byte[1024];
        var lineLength = 0;
        long consumed = 0;
        var done = false;

        int read;
        while (!done && (read = fs.Read(buffer, 0, buffer.Length)) > 0)
        {
            for (var i = 0; i < read; i++)
            {
                if (lineLength == lineBuffer.Length)
                    Array.Resize(ref lineBuffer, checked(lineBuffer.Length * 2));
                lineBuffer[lineLength++] = buffer[i];
                if (buffer[i] != (byte)'\n') continue;

                consumed += lineLength;
                result.Lines.Add(DecodeLine(lineBuffer, lineLength));
                lineLength = 0;

                if (result.Lines.Count >= maxLines) { done = true; break; }
            }
        }

        // lineBuffer 中未以换行结尾的残留是部分行，不消费，下次再读
        result.BytesConsumed = consumed;
        result.NewPosition = pos + consumed;
        return result;
    }

    private static string DecodeLine(byte[] bytes, int count)
    {
        var len = count;
        if (len > 0 && bytes[len - 1] == (byte)'\n') len--;
        if (len > 0 && bytes[len - 1] == (byte)'\r') len--;

        var start = 0;
        if (len >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) start = 3; // 跳过 BOM

        return len - start <= 0 ? string.Empty : Encoding.UTF8.GetString(bytes, start, len - start);
    }
}
