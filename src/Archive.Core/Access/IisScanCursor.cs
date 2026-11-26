using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace Archive.Core.Access
{
    /// <summary>单个 IIS 日志文件的读取水位。</summary>
    public sealed class IisFileCursor
    {
        public string Path { get; set; } = string.Empty;
        /// <summary>已消费到的字节偏移（只读增量）。</summary>
        public long Offset { get; set; }
        public long FileLength { get; set; }
        public DateTime LastWriteUtc { get; set; }
    }

    /// <summary>
    /// IIS 日志增量游标（PRD v3 R3）：记录每个日志文件已消费的字节偏移，只读新增部分。
    /// 轮转/清空检测：当前长度小于记录的偏移 → 视为新文件，从 0 重读并把代次记录在 FileLength 上。
    /// 注意：增量扫描与"每轮整体重算"的取舍——增量省 I/O，但**计数会跨轮累加**，
    /// 因此中心侧合并策略是"取较大值"，要求采集端对同一窗口内的计数保持单调（本实现满足：只增不减）。
    /// </summary>
    public sealed class IisScanCursor
    {
        public Dictionary<string, IisFileCursor> Files { get; set; } = new Dictionary<string, IisFileCursor>(StringComparer.OrdinalIgnoreCase);

        public long OffsetFor(string filePath)
            => Files.TryGetValue(filePath, out var c) ? c.Offset : 0L;

        /// <summary>是否需要从头读（首次见到该文件，或检测到轮转/清空）。</summary>
        public bool RequiresFullRead(string filePath, long currentLength)
        {
            if (!Files.TryGetValue(filePath, out var c)) return true;
            return currentLength < c.Offset;
        }

        public void Update(string filePath, long newOffset, long currentLength, DateTime lastWriteUtc)
        {
            Files[filePath] = new IisFileCursor
            { Path = filePath, Offset = newOffset, FileLength = currentLength, LastWriteUtc = lastWriteUtc };
        }

        public static IisScanCursor Load(string? path)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                {
                    var json = File.ReadAllText(path!);
                    var c = JsonSerializer.Deserialize<IisScanCursor>(json,
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                    if (c != null) return c;
                }
            }
            catch { /* 游标损坏 → 从头读，安全方向（多读不会少读） */ }
            return new IisScanCursor();
        }

        public void Save(string? path)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(path)) return;
                var dir = Path.GetDirectoryName(path!);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir!);
                File.WriteAllText(path!, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch { /* 保存失败不致命：下次从头读 */ }
        }
    }
}
