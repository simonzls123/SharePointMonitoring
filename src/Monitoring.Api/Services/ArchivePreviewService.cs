using System.Security.Cryptography;
using System.Text;

namespace Monitoring.Api.Services;

/// <summary>
/// 归档文件"自己的预览"（2026-09-20）：不依赖 Office Web App / OOS。
///
/// 设计要点：
///  · 浏览器里的 &lt;iframe&gt;/&lt;img&gt; 没法带自定义请求头，而中心的内容接口要鉴权 →
///    先用登录态换一张**短时效票据**（HMAC 签名，含 archiveId/文件名/用户/过期时间），
///    再把票据拼到内容 URL 上给浏览器用；
///  · 内容接口支持 Range（大 PDF 拖动/翻页只取需要的字节，不用整份下载）；
///  · 预览方式按扩展名决定：pdf/图片/文本 → 浏览器原生；docx → docx-preview；xlsx/xls → SheetJS；
///    其余（pptx/doc/zip/bin…）→ **直接下载**（用户要求"不支持的格式就让他直接下载"）；
///  · 大文件保护：Office/文本这类要"整份读进浏览器"的格式超过阈值就给下载，避免卡死浏览器。
/// </summary>
public sealed class ArchivePreviewService
{
    private readonly byte[] _key;

    /// <summary>office/文本需要整份读入浏览器渲染，超过该大小改为下载（默认 40MB）。</summary>
    public long MaxInlineOfficeBytes { get; init; } = 40L * 1024 * 1024;
    /// <summary>文本类预览上限（默认 2MB）。</summary>
    public long MaxInlineTextBytes { get; init; } = 2L * 1024 * 1024;

    /// <summary>
    /// Excel 单元格上限（默认 250000）：@silurus/ooxml 的 XLSX 解析器把该上限**编译进 Rust/WASM**，
    /// JS 侧不可调（实测：161817 行 × 10 列会抛 "OOXML resource limit exceeded: cells 250001 > 250000"）。
    /// 因此我们在中心侧用"读 xlsx 里 &lt;dimension&gt;"的廉价探测提前判定，超过就直接给下载，
    /// 不让浏览器白解析一遍再失败。
    /// </summary>
    public int MaxXlsxCells { get; init; } = 250_000;

    /// <summary>
    /// 廉价探测 xlsx 的单元格规模：只解压 `xl/worksheets/sheet*.xml` 的**开头一小段**，
    /// 从中读 `&lt;dimension ref="A1:J161818"/&gt;` 推算 行×列。
    /// 返回最大工作表的单元格数；无法判定（没有 dimension 元素/异常）返回 null。
    /// </summary>
    public static int? ProbeXlsxCells(Stream zipStream)
    {
        return ProbeXlsxShape(zipStream).Cells;
    }

    /// <summary>
    /// 轻量 XLSX 结构探测，区分两件完全不同的事：
    ///   · HasSheetPart=false → 这根本不是表格（后缀骗人/文件损坏），浏览器里会是**一片空白**，该直接给下载；
    ///   · HasSheetPart=true 且 Cells=null → 有工作表但读不出 dimension（现场实测 45MB 大表就是这样，
    ///     每个 sheet 只读前 4KB，大文件里 dimension 可能不在头部）——这时**不能**下"没有工作表"的结论。
    /// </summary>
    public static (bool HasSheetPart, int? Cells) ProbeXlsxShape(Stream zipStream)
    {
        try
        {
            using var zip = new System.IO.Compression.ZipArchive(zipStream, System.IO.Compression.ZipArchiveMode.Read, leaveOpen: true);
            var hasSheet = false;
            var max = 0;
            foreach (var e in zip.Entries)
            {
                if (!System.Text.RegularExpressions.Regex.IsMatch(e.FullName, @"^xl/worksheets/sheet\d+\.xml$",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase)) continue;
                hasSheet = true;
                using var s = e.Open();
                var buf = new byte[4096];
                var n = s.Read(buf, 0, buf.Length);
                var head = System.Text.Encoding.UTF8.GetString(buf, 0, n);
                var m = System.Text.RegularExpressions.Regex.Match(head,
                    @"<dimension[^>]*ref=""([A-Z]+)(\d+):([A-Z]+)(\d+)""",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (!m.Success) continue;
                var cols = ColumnIndex(m.Groups[3].Value);
                var rows = int.Parse(m.Groups[4].Value);
                var cells = cols * rows;
                if (cells > max) max = cells;
            }
            return (hasSheet, max > 0 ? max : null);
        }
        catch { return (false, null); }
    }

    private static int ColumnIndex(string letters)
    {
        var idx = 0;
        foreach (var c in letters.ToUpperInvariant()) idx = idx * 26 + (c - 'A' + 1);
        return idx;
    }

    /// <summary>
    /// OOXML 结构健康度粗判（2026-09-20）：现场需要区分"损坏文件（Word 打开要修复）"和"格式不支持"。
    ///
    /// 实测（本机 6 种损坏样本）浏览器引擎对损坏文件**只报同一句**
    /// `Error page size must be positive`，用户看不出所以然；而"缺 [Content_Types].xml""关系引用错误"
    /// 这类它反而能渲染。因此这里做**廉价结构体检**：zip 能否打开、主部件是否存在、
    /// 主文档 XML 开头一段是否良构（流式 XmlReader + 字节上限，避免为一个大文件整份解压）。
    ///
    /// 返回 (damaged, reason)；damaged=false 表示"没查出问题"（不等于绝对健康，引擎那关仍可能失败）。
    /// </summary>
    public static (bool Damaged, string? Reason) ProbeOoxmlDamage(Stream zipStream, string? fileName)
    {
        var ext = (Path.GetExtension(fileName ?? string.Empty) ?? string.Empty).ToLowerInvariant();
        string? mainPart = ext switch
        {
            ".docx" or ".docm" => "word/document.xml",
            ".pptx" or ".pptm" => "ppt/presentation.xml",
            ".xlsx" or ".xlsm" => "xl/workbook.xml",
            _ => null
        };
        if (mainPart == null) return (false, null);
        try
        {
            using var zip = new System.IO.Compression.ZipArchive(zipStream, System.IO.Compression.ZipArchiveMode.Read, leaveOpen: true);
            var main = zip.GetEntry(mainPart);
            if (main == null)
                return (true, $"包内缺少主部件 {mainPart}（文件结构损坏，Office 打开时通常需要修复）");

            // 主部件 XML 良构性：流式读，最多读 4MB，只看是否能顺利解析到该范围内
            const int cap = 4 * 1024 * 1024;
            using var s = main.Open();
            using var reader = System.Xml.XmlReader.Create(new CappedStream(s, cap),
                new System.Xml.XmlReaderSettings { DtdProcessing = System.Xml.DtdProcessing.Prohibit, IgnoreWhitespace = true });
            try
            {
                while (reader.Read()) { }
            }
            catch (System.Xml.XmlException ex)
            {
                return (true, $"主部件 XML 不完整或非法（{ex.Message.Split('\n')[0]}），文件结构损坏，Office 打开时通常需要修复");
            }
            return (false, null);
        }
        catch (InvalidDataException)
        {
            return (true, "压缩包已损坏（无法解压），需要 Office 修复后重新归档");
        }
        catch (Exception ex)
        {
            return (true, "读取文件结构失败：" + ex.Message);
        }
    }

    /// <summary>只允许读取前 N 字节的包装流：XML 体检不必整份解压（大文件尤其重要）。</summary>
    private sealed class CappedStream : Stream
    {
        private readonly Stream _inner;
        private readonly int _cap;
        private int _read;
        public CappedStream(Stream inner, int cap) { _inner = inner; _cap = cap; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _read; set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_read >= _cap) return 0;
            var n = _inner.Read(buffer, offset, Math.Min(count, _cap - _read));
            _read += n;
            return n;
        }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) _inner.Dispose(); base.Dispose(disposing); }
    }

    public ArchivePreviewService(string? secret, string? farmId, string? connectionString)
    {
        // 未显式配置密钥时，用"农场标识 + 监控库连接串"派生一个稳定密钥（不落盘、不输出到页面）
        var material = "spm-preview-v1|" + (farmId ?? "") + "|" + (secret ?? "") + "|" + (connectionString ?? "");
        _key = SHA256.HashData(Encoding.UTF8.GetBytes(material));
    }

    public string IssueTicket(string archiveId, string fileName, string user, TimeSpan? ttl = null, string variant = "orig")
    {
        var exp = DateTimeOffset.UtcNow.Add(ttl ?? TimeSpan.FromMinutes(30)).ToUnixTimeSeconds();
        var payload = string.Join("|", archiveId, Encode(fileName), Encode(user), exp.ToString(), Encode(variant));
        var sig = Sign(payload);
        return Base64Url(Encoding.UTF8.GetBytes(payload)) + "." + sig;
    }

    /// <summary>校验票据；通过则返回票据里的用户、文件名与变体（orig=原件 / repair=修复副本）。</summary>
    public bool TryValidateTicket(string? ticket, string archiveId, out string user, out string fileName, out string variant)
    {
        user = string.Empty; fileName = string.Empty; variant = "orig";
        if (string.IsNullOrWhiteSpace(ticket)) return false;
        var parts = ticket.Split('.');
        if (parts.Length != 2) return false;
        string payload;
        try { payload = Encoding.UTF8.GetString(FromBase64Url(parts[0])); }
        catch { return false; }
        if (!CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(Sign(payload)), Encoding.ASCII.GetBytes(parts[1]))) return false;

        var f = payload.Split('|');
        if (f.Length != 5) return false;
        if (!string.Equals(f[0], archiveId, StringComparison.Ordinal)) return false;
        if (!long.TryParse(f[3], out var exp)) return false;
        if (DateTimeOffset.FromUnixTimeSeconds(exp) < DateTimeOffset.UtcNow) return false;
        fileName = Decode(f[1]);
        user = Decode(f[2]);
        variant = Decode(f[4]);
        return true;
    }

    /// <summary>按扩展名 + 大小决定"怎么给用户看"。</summary>
    public (string Viewer, string Reason) ResolveViewer(string? fileName, long length)
    {
        var ext = (Path.GetExtension(fileName ?? string.Empty) ?? string.Empty).ToLowerInvariant();
        switch (ext)
        {
            case ".pdf":
                return ("pdf", "浏览器内置 PDF 阅读器（支持大文件按需分段读取）");
            case ".png": case ".jpg": case ".jpeg": case ".gif": case ".bmp": case ".webp": case ".svg":
                return ("image", "图片原生预览");
            case ".txt": case ".log": case ".csv": case ".md": case ".json": case ".xml": case ".yml": case ".yaml": case ".ini": case ".config":
                return length <= MaxInlineTextBytes ? ("text", "文本预览") : ("download", $"文本超过 {MaxInlineTextBytes / 1024 / 1024}MB，建议下载查看");
            case ".docx":
                return length <= MaxInlineOfficeBytes
                    ? ("docx", "浏览器内 Rust/WASM 解析渲染（@silurus/ooxml，只读、分页）")
                    : ("download", $"Word 文件 {length / 1024 / 1024}MB 超过浏览器解析上限，建议下载");
            case ".xlsx": case ".xlsm":
                return length <= MaxInlineOfficeBytes
                    ? ("xlsx", "浏览器内 Rust/WASM 解析渲染（@silurus/ooxml，只读、多工作表）")
                    : ("download", $"Excel 文件 {length / 1024 / 1024}MB 超过浏览器解析上限，建议下载");
            case ".pptx":
                return length <= MaxInlineOfficeBytes
                    ? ("pptx", "浏览器内 Rust/WASM 解析渲染（@silurus/ooxml，只读、翻页）")
                    : ("download", $"PPT 文件 {length / 1024 / 1024}MB 超过浏览器解析上限，建议下载");
            case ".doc": case ".xls": case ".ppt": case ".docm": case ".pptm":
                // 非 OOXML（OLE/BIFF 老格式）：浏览器引擎不支持 → 下载；若服务端启用了 LibreOffice 转换，页面会先试转 PDF
                return ("download", "老版 Office 二进制格式不支持浏览器内预览（可下载；服务端装了 LibreOffice 时会自动转 PDF 预览）");
            case ".odt": case ".ods": case ".odp": case ".rtf": case ".zip": case ".7z": case ".rar":
                return ("download", "该格式不支持在线预览，直接下载");
            default:
                return ("download", "未识别格式，直接下载");
        }
    }

    public static string ContentTypeFor(string? fileName)
    {
        var ext = (Path.GetExtension(fileName ?? string.Empty) ?? string.Empty).ToLowerInvariant();
        return ext switch
        {
            ".pdf" => "application/pdf",
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".bmp" => "image/bmp",
            ".webp" => "image/webp",
            ".svg" => "image/svg+xml",
            ".txt" or ".log" or ".ini" or ".config" => "text/plain; charset=utf-8",
            ".csv" => "text/csv; charset=utf-8",
            ".md" => "text/markdown; charset=utf-8",
            ".json" => "application/json; charset=utf-8",
            ".xml" => "application/xml; charset=utf-8",
            ".yml" or ".yaml" => "text/yaml; charset=utf-8",
            ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            ".xls" => "application/vnd.ms-excel",
            ".pptx" => "application/vnd.openxmlformats-officedocument.presentationml.presentation",
            ".zip" => "application/zip",
            _ => "application/octet-stream"
        };
    }

    private string Sign(string payload)
    {
        using var h = new HMACSHA256(_key);
        return Base64Url(h.ComputeHash(Encoding.UTF8.GetBytes(payload)));
    }

    private static string Encode(string s) => Base64Url(Encoding.UTF8.GetBytes(s ?? string.Empty));
    private static string Decode(string s) => Encoding.UTF8.GetString(FromBase64Url(s));

    private static string Base64Url(byte[] b) =>
        Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] FromBase64Url(string s)
    {
        var t = s.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(t.PadRight(t.Length + (4 - t.Length % 4) % 4, '='));
    }
}
