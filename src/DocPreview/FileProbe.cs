using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;

namespace DocPreview;

public enum ContainerKind { Unknown, Zip, Ole, Pdf, Rtf, Image, Text }

/// <summary>体检结论（PRD §8 的 C1–C4）。</summary>
public sealed record ProbeResult
{
    public required ContainerKind Container { get; init; }
    /// <summary>C1：容器基本完好（魔数、长度、尾部结构）。</summary>
    public required bool ContainerOk { get; init; }
    /// <summary>C2：OOXML 核心部件/XML/rels（非 OOXML 时为 null）。</summary>
    public bool? PartsOk { get; init; }
    /// <summary>C3：OLE/CFB 关键流（非老格式时为 null）。</summary>
    public bool? StreamsOk { get; init; }
    /// <summary>OOXML 主部件是否**存在**（存在但 XML 坏 vs 整个部件缺失，处理策略不同）。</summary>
    public bool? RequiredPartPresent { get; init; }
    /// <summary>xlsx 单元格数（用于大表降级）。</summary>
    public int? CellCount { get; init; }
    public string? Note { get; init; }
    public bool IsOoxml { get; init; }
    public bool IsLegacyOffice { get; init; }
    /// <summary>老格式体检时找到/缺失的关键流名。</summary>
    public string? RequiredStream { get; init; }

    public bool Healthy => ContainerOk && PartsOk != false && StreamsOk != false;
}

/// <summary>
/// 文件体检（PRD §8 的 C1/C2/C3）与类型判定。
/// 只读、只做必要解析；任何异常都归入"不可读"而不会抛出。
/// </summary>
public static class FileProbe
{
    public static bool IsOoxmlExt(string ext) =>
        ext is ".docx" or ".docm" or ".dotx" or ".xlsx" or ".xlsm" or ".xltx" or ".pptx" or ".pptm" or ".potx";

    public static bool IsLegacyOfficeExt(string ext) =>
        ext is ".doc" or ".dot" or ".xls" or ".xlt" or ".ppt" or ".pot" or ".pps";

    /// <summary>老格式 → 目标新格式（PRD §4）。</summary>
    public static string TargetExtFor(string ext) => ext switch
    {
        ".doc" or ".dot" => ".docx",
        ".xls" or ".xlt" => ".xlsx",
        ".ppt" or ".pot" or ".pps" => ".pptx",
        _ => ext
    };

    /// <summary>老格式对应的 OLE 关键流（PRD §8 C3）。</summary>
    public static string[] RequiredStreamsFor(string ext) => ext switch
    {
        ".doc" or ".dot" => new[] { "WordDocument" },
        ".xls" or ".xlt" => new[] { "Workbook", "Book" },
        ".ppt" or ".pot" or ".pps" => new[] { "PowerPoint Document" },
        _ => Array.Empty<string>()
    };

    /// <summary>OOXML 主部件（PRD §8 C2）。</summary>
    public static string? RequiredPartFor(string ext) => ext switch
    {
        ".docx" or ".docm" or ".dotx" => "word/document.xml",
        ".xlsx" or ".xlsm" or ".xltx" => "xl/workbook.xml",
        ".pptx" or ".pptm" or ".potx" => "ppt/presentation.xml",
        _ => null
    };

    public static ContainerKind Classify(ReadOnlySpan<byte> head)
    {
        if (head.Length >= 8 && head[0] == 0xD0 && head[1] == 0xCF && head[2] == 0x11 && head[3] == 0xE0 &&
            head[4] == 0xA1 && head[5] == 0xB1 && head[6] == 0x1A && head[7] == 0xE1) return ContainerKind.Ole;
        if (head.Length >= 4 && head[0] == 0x50 && head[1] == 0x4B && (head[2] == 0x03 || head[2] == 0x05 || head[2] == 0x07)) return ContainerKind.Zip;
        if (head.Length >= 5 && head[0] == 0x25 && head[1] == 0x50 && head[2] == 0x44 && head[3] == 0x46 && head[4] == 0x2D) return ContainerKind.Pdf;
        if (head.Length >= 5 && head[0] == 0x7B && head[1] == 0x5C && head[2] == 0x72 && head[3] == 0x74 && head[4] == 0x66) return ContainerKind.Rtf;
        if (head.Length >= 8 && head[0] == 0x89 && head[1] == 0x50 && head[2] == 0x4E && head[3] == 0x47) return ContainerKind.Image;
        if (head.Length >= 3 && head[0] == 0xFF && head[1] == 0xD8 && head[2] == 0xFF) return ContainerKind.Image;
        if (head.Length >= 6 && head[0] == 0x47 && head[1] == 0x49 && head[2] == 0x46 && head[3] == 0x38) return ContainerKind.Image;
        if (head.Length >= 2 && head[0] == 0x42 && head[1] == 0x4D) return ContainerKind.Image;
        return ContainerKind.Unknown;
    }

    public static ProbeResult Probe(string path, string fileName, int cellCap = 250_000)
    {
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        long length;
        try { length = new FileInfo(path).Length; }
        catch (Exception ex) { return Unreadable($"读不到文件：{ex.Message}"); }

        if (length == 0) return Unreadable("文件是空的（0 字节）");

        var head = new byte[Math.Min(8, (int)Math.Min(length, 8))];
        try
        {
            using var fs = File.OpenRead(path);
            fs.ReadExactly(head, 0, head.Length);
        }
        catch (Exception ex) { return Unreadable($"读不到文件头：{ex.Message}"); }

        var kind = Classify(head);
        var isOoxml = IsOoxmlExt(ext);
        var isLegacy = IsLegacyOfficeExt(ext);

        // 「把 txt 改名成 .docx」这类文件：先判内容是不是纯文本，再谈扩展名是否符合。
        // 按文本预览（毫秒级、诚实）远好于丢给 LibreOffice 白等十几秒或直接判不可读。
        if (kind == ContainerKind.Unknown && LooksLikeText(path))
        {
            var mismatch = isOoxml || isLegacy;
            return new ProbeResult
            {
                Container = ContainerKind.Text,
                ContainerOk = !mismatch,
                IsOoxml = isOoxml,
                IsLegacyOffice = isLegacy,
                Note = mismatch ? $"文件内容其实是纯文本，与扩展名（{ext}）不符" : null
            };
        }

        // 扩展名与真实容器不符（例如把 txt 改名成 .docx）：必须判为损坏，
        // 否则会把"看起来是 docx"的文件塞给 Viewer，让用户看到一片空白。
        if ((isOoxml && kind != ContainerKind.Zip) || (isLegacy && kind != ContainerKind.Ole))
        {
            return new ProbeResult
            {
                Container = kind,
                ContainerOk = false,
                IsOoxml = isOoxml,
                IsLegacyOffice = isLegacy,
                PartsOk = isOoxml ? false : null,
                StreamsOk = isLegacy ? false : null,
                Note = $"文件内容与扩展名（{ext}）不符：实际是 {Describe(kind)}"
            };
        }

        // 扩展名与内容不符是常见"半损坏"形态，这里先看容器。
        if (kind == ContainerKind.Unknown)
        {
            if (LooksLikeText(path))
                return new ProbeResult { Container = ContainerKind.Text, ContainerOk = true, IsOoxml = false, IsLegacyOffice = false, Note = null };
            return Unreadable("文件头不是已知的 Office / PDF / 图片 / 文本格式");
        }

        switch (kind)
        {
            case ContainerKind.Zip:
            {
                var eocd = HasZipEnd(path);
                if (!eocd && length > 64 * 1024)
                    return new ProbeResult { Container = kind, ContainerOk = false, IsOoxml = isOoxml, Note = "ZIP 尾部结构缺失（文件被截断？）" };
                if (!isOoxml) return new ProbeResult { Container = kind, ContainerOk = true, IsOoxml = false };
                return ProbeOoxml(path, ext, cellCap);
            }
            case ContainerKind.Ole:
            {
                if (!isLegacy) return new ProbeResult { Container = kind, ContainerOk = true, IsLegacyOffice = false };
                var streams = Cfb.TryListStreams(path, out var err);
                if (streams is null)
                    return new ProbeResult { Container = kind, ContainerOk = false, StreamsOk = false, IsLegacyOffice = true, Note = "OLE 复合文档目录不可读：" + err };
                var required = RequiredStreamsFor(ext);
                var found = required.FirstOrDefault(r => streams.Any(s => string.Equals(s, r, StringComparison.OrdinalIgnoreCase)));
                return new ProbeResult
                {
                    Container = kind, ContainerOk = true, IsLegacyOffice = true,
                    RequiredStream = found ?? required.FirstOrDefault(),
                    StreamsOk = found is not null,
                    Note = found is null ? $"OLE 里找不到关键流（{string.Join(" / ", required)}），文件可能已损坏" : null
                };
            }
            case ContainerKind.Pdf:
            {
                var eof = HasPdfEof(path);
                return new ProbeResult { Container = kind, ContainerOk = eof, Note = eof ? null : "PDF 末尾缺少 %%EOF（文件被截断？）" };
            }
            default:
                return new ProbeResult { Container = kind, ContainerOk = true, IsLegacyOffice = false };
        }
    }

    /// <summary>C2：OOXML 核心部件 + XML 可解析 + rels。</summary>
    private static ProbeResult ProbeOoxml(string path, string ext, int cellCap)
    {
        try
        {
            using var zip = ZipFile.OpenRead(path);
            var names = zip.Entries.Select(e => e.FullName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var required = RequiredPartFor(ext);
            if (required is null) return ZipOk(true, null, null);
            if (!names.Contains(required))
                return ZipOk(false, $"缺少核心部件 {required}", null, requiredPresent: false);

            var entry = zip.GetEntry(required);
            if (entry is null) return ZipOk(false, $"缺少核心部件 {required}", null, requiredPresent: false);
            // 核心部件必须是**可解析的 XML**——半截 XML 正是最常见的"能打开但内容丢了"的损坏形态。
            using (var s = entry.Open())
            {
                var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, IgnoreWhitespace = true };
                using var reader = XmlReader.Create(s, settings);
                var elements = 0;
                while (reader.Read())
                {
                    if (++elements > 5_000_000) break;
                }
            }

            var hasRels = names.Contains("_rels/.rels") ||
                          names.Any(n => n.EndsWith(".rels", StringComparison.OrdinalIgnoreCase));
            if (!hasRels) return ZipOk(false, "缺少关系部件（.rels）", null, requiredPresent: true);

            int? cells = null;
            if (ext is ".xlsx" or ".xlsm" or ".xltx")
            {
                cells = CountXlsxCells(zip, cellCap);
                if (cells is not null && cells > cellCap)
                    return ZipOk(true, $"工作表单元格数超过上限（{cells} > {cellCap}）", cells, true, true);
            }
            return ZipOk(true, null, cells, true, true);
        }
        catch (InvalidDataException ex)
        {
            // ZIP 结构本身坏了（本地文件头/中央目录被破坏）：容器不可信，
            // 交给 LibreOffice 重存也没有意义（它同样打不开），直接走抢救/下载。
            return ZipOk(false, "ZIP 结构损坏：" + ex.Message, null, false);
        }
        catch (Exception ex)
        {
            return ZipOk(false, "解析失败：" + ex.Message, null, true);
        }

        ProbeResult ZipOk(bool? partsOk, string? note, int? cells = null, bool containerOk = true, bool requiredPresent = true) => new()
        {
            Container = ContainerKind.Zip,
            ContainerOk = containerOk,
            IsOoxml = true,
            PartsOk = partsOk,
            RequiredPartPresent = requiredPresent,
            CellCount = cells,
            Note = note
        };
    }

    /// <summary>统计 xlsx 单元格数（不整份解析 XML，按工作表流式计数，超过上限即停）。</summary>
    public static int CountXlsxCells(ZipArchive zip, int cap)
    {
        var total = 0;
        foreach (var entry in zip.Entries)
        {
            if (!entry.FullName.StartsWith("xl/worksheets/", StringComparison.OrdinalIgnoreCase)) continue;
            if (!entry.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                using var stream = entry.Open();
                using var reader = new StreamReader(stream, Encoding.UTF8);
                var buffer = new char[64 * 1024];
                var tail = string.Empty;
                int read;
                while ((read = reader.Read(buffer, 0, buffer.Length)) > 0)
                {
                    var chunk = tail + new string(buffer, 0, read);
                    total += Regex.Matches(chunk, "<c[ /]").Count;
                    tail = chunk.Length > 8 ? chunk[^8..] : chunk;
                    if (total > cap) return total;
                }
            }
            catch { /* 单张工作表读不了不影响其它表 */ }
        }
        return total;
    }

    private static bool HasZipEnd(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            var take = (int)Math.Min(fs.Length, 66_000);
            fs.Seek(-take, SeekOrigin.End);
            var buf = new byte[take];
            fs.ReadExactly(buf, 0, take);
            for (var i = buf.Length - 22; i >= 0; i--)
                if (buf[i] == 0x50 && buf[i + 1] == 0x4B && buf[i + 2] == 0x05 && buf[i + 3] == 0x06) return true;
            return false;
        }
        catch { return false; }
    }

    private static bool HasPdfEof(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            var take = (int)Math.Min(fs.Length, 4096);
            fs.Seek(-take, SeekOrigin.End);
            var buf = new byte[take];
            fs.ReadExactly(buf, 0, take);
            var text = Encoding.ASCII.GetString(buf);
            return text.Contains("%%EOF", StringComparison.Ordinal);
        }
        catch { return false; }
    }

    private static bool LooksLikeText(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            var buf = new byte[(int)Math.Min(fs.Length, 4096)];
            var read = fs.Read(buf, 0, buf.Length);
            if (read == 0) return false;
            var bad = 0;
            for (var i = 0; i < read; i++)
            {
                var b = buf[i];
                if (b == 0) return false;                                   // 有 NUL 基本不是文本
                if (b < 0x09 || (b > 0x0D && b < 0x20)) bad++;
            }
            return bad * 100 / read < 5;
        }
        catch { return false; }
    }

    private static ProbeResult Unreadable(string note) => new()
    {
        Container = ContainerKind.Unknown,
        ContainerOk = false,
        Note = note
    };

    private static string Describe(ContainerKind kind) => kind switch
    {
        ContainerKind.Zip => "ZIP 压缩包",
        ContainerKind.Ole => "OLE 复合文档",
        ContainerKind.Pdf => "PDF",
        ContainerKind.Rtf => "RTF",
        ContainerKind.Image => "图片",
        ContainerKind.Text => "纯文本",
        _ => "未知二进制"
    };
}

/// <summary>
/// 极简 OLE2 / CFB 目录读取（只为了 C3 体检：确认关键流是否存在）。
/// 只实现"读头 → 读 FAT → 走目录链 → 列出条目名"，不解析流内容。
/// </summary>
public static class Cfb
{
    private const uint EndOfChain = 0xFFFFFFFE;
    private const uint FreeSector = 0xFFFFFFFF;

    public static List<string>? TryListStreams(string path, out string? error)
    {
        error = null;
        try
        {
            using var fs = File.OpenRead(path);
            var header = new byte[512];
            if (fs.Read(header, 0, 512) != 512) { error = "文件不足 512 字节"; return null; }

            var sectorShift = BitConverter.ToUInt16(header, 30);
            if (sectorShift is < 7 or > 20) { error = "扇区大小异常"; return null; }
            var sectorSize = 1 << sectorShift;

            var numFatSectors = BitConverter.ToUInt32(header, 44);
            var firstDirSector = BitConverter.ToUInt32(header, 48);
            if (numFatSectors == 0 || numFatSectors > 1_000_000) { error = "FAT 数异常"; return null; }

            // DIFAT：头部前 109 项 + 后续 DIFAT 扇区（这里只需前 109 项覆盖绝大多数文件）
            var fatSectors = new List<uint>();
            for (var i = 0; i < 109 && fatSectors.Count < numFatSectors; i++)
            {
                var sector = BitConverter.ToUInt32(header, 76 + i * 4);
                if (sector is EndOfChain or FreeSector) break;
                fatSectors.Add(sector);
            }
            if (fatSectors.Count == 0) { error = "找不到 FAT"; return null; }

            var fat = new List<uint>();
            var sectorBuf = new byte[sectorSize];
            foreach (var fatSector in fatSectors)
            {
                if (!ReadSector(fs, fatSector, sectorSize, sectorBuf)) { error = "FAT 扇区越界"; return null; }
                for (var off = 0; off + 4 <= sectorSize; off += 4) fat.Add(BitConverter.ToUInt32(sectorBuf, off));
            }

            var names = new List<string>();
            var dirSector = firstDirSector;
            var guard = 0;
            while (dirSector != EndOfChain && guard++ < 4096)
            {
                if (!ReadSector(fs, dirSector, sectorSize, sectorBuf)) break;
                for (var off = 0; off + 128 <= sectorSize; off += 128)
                {
                    var nameLen = BitConverter.ToUInt16(sectorBuf, off + 64);
                    var type = sectorBuf[off + 66];
                    if (type != 2 || nameLen < 2 || nameLen > 64) continue;   // 2 = stream
                    var name = Encoding.Unicode.GetString(sectorBuf, off, nameLen - 2);
                    if (!string.IsNullOrWhiteSpace(name)) names.Add(name);
                }
                if (dirSector >= fat.Count) break;
                dirSector = fat[(int)dirSector];
            }
            return names;
        }
        catch (Exception ex) { error = ex.Message; return null; }
    }

    private static bool ReadSector(FileStream fs, uint sector, int sectorSize, byte[] buffer)
    {
        var offset = (long)(sector + 1) * sectorSize;
        if (offset < 0 || offset + sectorSize > fs.Length) return false;
        fs.Seek(offset, SeekOrigin.Begin);
        return fs.Read(buffer, 0, sectorSize) == sectorSize;
    }
}
