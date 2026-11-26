using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Archive.Core.Access
{
    public sealed class IisIncrementalReadResult
    {
        public List<string> Lines { get; } = new List<string>();
        public long NewOffset { get; set; }
        public long FileLength { get; set; }
        public bool RotationDetected { get; set; }
        public bool ReachedMaxLines { get; set; }
    }

    /// <summary>
    /// IIS 日志按字节增量读取（PRD v3 R3）：从游标偏移继续读，只消费以换行结尾的完整行。
    /// - 允许 IIS 同时写（FileShare.ReadWrite）；
    /// - 轮转/清空（当前长度 &lt; 偏移）→ 从头读并标记 RotationDetected；
    /// - 不消费未以换行结尾的残行，避免半行入库（下次继续读）。
    /// </summary>
    public static class IisLogIncrementalReader
    {
        public static IisIncrementalReadResult ReadBatch(string path, long offset, int maxLines)
        {
            var result = new IisIncrementalReadResult();
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024))
            {
                result.FileLength = fs.Length;
                if (offset > fs.Length) { offset = 0; result.RotationDetected = true; }
                fs.Seek(offset, SeekOrigin.Begin);

                var buffer = new byte[64 * 1024];
                var line = new List<byte>(1024);
                var consumed = offset;      // 已消费到的字节位置（只推进到完整行末尾）
                var position = offset;      // 当前读到的字节位置
                int read;
                while ((read = fs.Read(buffer, 0, buffer.Length)) > 0)
                {
                    for (var i = 0; i < read; i++)
                    {
                        position++;
                        line.Add(buffer[i]);
                        if (buffer[i] != (byte)'\n') continue;
                        result.Lines.Add(Decode(line));
                        line.Clear();
                        consumed = position;                 // 完整行 → 推进游标
                        if (maxLines > 0 && result.Lines.Count >= maxLines)
                        {
                            result.ReachedMaxLines = true;
                            break;
                        }
                    }
                    if (result.ReachedMaxLines) break;
                }
                result.NewOffset = consumed;                 // 未以换行结尾的残行不消费，留待下次
            }
            return result;
        }

        private static string Decode(List<byte> bytes)
        {
            var len = bytes.Count;
            while (len > 0 && (bytes[len - 1] == (byte)'\n' || bytes[len - 1] == (byte)'\r')) len--;
            var arr = new byte[len];
            for (var i = 0; i < len; i++) arr[i] = bytes[i];
            return Encoding.UTF8.GetString(arr);
        }

        /// <summary>
        /// 读取日志文件开头的 `#Fields:` 头（**增量读取必需**）。
        ///
        /// 现场事故（2026-09-22）：`ReadBatch` 从游标偏移继续读，批次里**不含文件头的 #Fields 行**，
        /// 而调用方（IisLogScanner.Scan / ScanMultiSite）只在批次内看到头时才设定字段表 →
        /// 每个增量批次都被当成"头解析前的行"全部跳过。表现为采集器日志
        /// `新增行=718 接受=0 噪声=0 他站=0 非文档=0`：看着在跑，实际一条都没入库
        /// （doc_access_summary 的可信起点停在最后一次"从头重读"的时刻）。
        /// 因此解析批次前必须先单独取头。
        /// </summary>
        public static string[]? TryReadHeader(string path, int maxBytes = 16 * 1024)
        {
            try
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 8192))
                {
                    var buffer = new byte[Math.Min(maxBytes, fs.Length > 0 ? (int)Math.Min(maxBytes, fs.Length) : 0)];
                    if (buffer.Length == 0) return null;
                    var read = fs.Read(buffer, 0, buffer.Length);
                    var text = Encoding.UTF8.GetString(buffer, 0, read);
                    foreach (var raw in text.Split('\n'))
                    {
                        var line = raw.TrimEnd('\r').Trim();
                        if (line.Length == 0) continue;
                        if (line.StartsWith("#Fields:", StringComparison.OrdinalIgnoreCase))
                        {
                            var fields = line.Substring("#Fields:".Length).Trim()
                                .Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                            if (fields.Length > 0) return fields;
                        }
                    }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return null;
        }
    }
}
