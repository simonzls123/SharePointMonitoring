using System.Globalization;
using System.Text;
using ClosedXML.Excel;
using iTextSharp.text;
using iTextSharp.text.pdf;

namespace Monitoring.Api.Services;

public sealed record ReportTable(
    string Title, IReadOnlyList<string> Columns, IReadOnlyList<IReadOnlyList<string>> Rows);

public sealed record ReportSection(
    string Heading, string? Narrative, IReadOnlyList<ReportTable> Tables);

public sealed record ReportDocument(
    string Title, string Subtitle, string Summary,
    DateTime GeneratedUtc, IReadOnlyList<ReportSection> Sections,
    IReadOnlyDictionary<string, string>? Metadata = null);

/// <summary>
/// 容量与压测报告导出。Markdown/XLSX/PDF 都由同一个 ReportDocument 生成，
/// 避免页面、审计档案和汇报文件使用不同口径。
/// </summary>
public sealed class ReportExportService
{
    public (byte[] Content, string ContentType, string FileName) Export(
        ReportDocument report, string format, string fileStem)
    {
        var normalized = (format ?? "md").Trim().ToLowerInvariant();
        var safeStem = SafeFileName(fileStem);
        return normalized switch
        {
            "md" or "markdown" => (Encoding.UTF8.GetBytes(ToMarkdown(report)), "text/markdown; charset=utf-8",
                safeStem + ".md"),
            "xlsx" or "excel" => (ToExcel(report), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
                safeStem + ".xlsx"),
            "pdf" => (ToPdf(report), "application/pdf", safeStem + ".pdf"),
            _ => throw new ArgumentException("format 只支持 md、pdf、xlsx")
        };
    }

    public static string ToMarkdown(ReportDocument report)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# " + report.Title).AppendLine();
        if (!string.IsNullOrWhiteSpace(report.Subtitle))
            sb.AppendLine("> " + Clean(report.Subtitle)).AppendLine();
        sb.AppendLine($"- 生成时间（UTC）：{report.GeneratedUtc:yyyy-MM-dd HH:mm:ss}");
        if (report.Metadata != null)
            foreach (var pair in report.Metadata)
                sb.AppendLine($"- {Clean(pair.Key)}：{Clean(pair.Value)}");
        sb.AppendLine().AppendLine(Clean(report.Summary)).AppendLine();
        foreach (var section in report.Sections)
        {
            sb.AppendLine("## " + Clean(section.Heading)).AppendLine();
            if (!string.IsNullOrWhiteSpace(section.Narrative))
                sb.AppendLine(Clean(section.Narrative)).AppendLine();
            foreach (var table in section.Tables)
            {
                sb.AppendLine("### " + Clean(table.Title)).AppendLine();
                sb.AppendLine("| " + string.Join(" | ", table.Columns.Select(Clean)) + " |");
                sb.AppendLine("| " + string.Join(" | ", table.Columns.Select(_ => "---")) + " |");
                foreach (var row in table.Rows)
                    sb.AppendLine("| " + string.Join(" | ", row.Select(Clean)) + " |");
                sb.AppendLine();
            }
        }
        return sb.ToString();
    }

    public static byte[] ToExcel(ReportDocument report)
    {
        using var workbook = new XLWorkbook();
        var summary = workbook.Worksheets.Add("摘要");
        var row = 1;
        summary.Cell(row, 1).Value = report.Title;
        summary.Cell(row, 1).Style.Font.Bold = true;
        summary.Cell(row, 1).Style.Font.FontSize = 16;
        summary.Range(row, 1, row, 4).Merge();
        row += 2;
        summary.Cell(row++, 1).Value = "生成时间（UTC）";
        summary.Cell(row - 1, 2).Value = report.GeneratedUtc.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        if (report.Metadata != null)
        {
            foreach (var pair in report.Metadata)
            {
                summary.Cell(row, 1).Value = pair.Key;
                summary.Cell(row, 2).Value = pair.Value;
                row++;
            }
        }
        summary.Cell(row++, 1).Value = "结论";
        summary.Cell(row - 1, 2).Value = report.Summary;
        summary.Cell(row - 1, 2).Style.Alignment.WrapText = true;
        summary.Range(row - 1, 2, row - 1, 4).Merge();
        summary.Columns(1, 4).AdjustToContents(10, 80);

        var detail = workbook.Worksheets.Add("明细");
        var r = 1;
        foreach (var section in report.Sections)
        {
            detail.Cell(r, 1).Value = section.Heading;
            detail.Cell(r, 1).Style.Font.Bold = true;
            detail.Cell(r, 1).Style.Font.FontSize = 13;
            detail.Range(r, 1, r, Math.Max(2, section.Tables.FirstOrDefault()?.Columns.Count ?? 2)).Merge();
            r++;
            if (!string.IsNullOrWhiteSpace(section.Narrative))
            {
                detail.Cell(r++, 1).Value = section.Narrative;
                detail.Cell(r - 1, 1).Style.Alignment.WrapText = true;
            }
            foreach (var table in section.Tables)
            {
                detail.Cell(r++, 1).Value = table.Title;
                detail.Cell(r - 1, 1).Style.Font.Bold = true;
                for (var c = 0; c < table.Columns.Count; c++)
                    detail.Cell(r, c + 1).Value = table.Columns[c];
                detail.Range(r, 1, r, table.Columns.Count).Style.Font.Bold = true;
                detail.Range(r, 1, r, table.Columns.Count).Style.Fill.BackgroundColor = XLColor.LightGray;
                r++;
                foreach (var source in table.Rows)
                {
                    for (var c = 0; c < Math.Min(source.Count, table.Columns.Count); c++)
                        detail.Cell(r, c + 1).Value = source[c];
                    r++;
                }
                r++;
            }
        }
        detail.Columns().AdjustToContents(10, 60);
        using var ms = new MemoryStream();
        workbook.SaveAs(ms);
        return ms.ToArray();
    }

    public static byte[] ToPdf(ReportDocument report)
    {
        var fontPath = ResolveChineseFont();
        var baseFont = BaseFont.CreateFont(fontPath, BaseFont.IDENTITY_H, BaseFont.EMBEDDED);
        var titleFont = new Font(baseFont, 18, Font.BOLD);
        var headingFont = new Font(baseFont, 13, Font.BOLD);
        var bodyFont = new Font(baseFont, 9, Font.NORMAL);
        var smallFont = new Font(baseFont, 8, Font.NORMAL);
        using var output = new MemoryStream();
        var doc = new Document(PageSize.A4.Rotate(), 28, 28, 28, 28);
        PdfWriter.GetInstance(doc, output);
        doc.Open();
        doc.Add(new Paragraph(report.Title, titleFont));
        if (!string.IsNullOrWhiteSpace(report.Subtitle))
            doc.Add(new Paragraph(report.Subtitle, bodyFont));
        doc.Add(new Paragraph($"生成时间（UTC）：{report.GeneratedUtc:yyyy-MM-dd HH:mm:ss}", smallFont));
        if (report.Metadata != null)
            foreach (var pair in report.Metadata)
                doc.Add(new Paragraph($"{pair.Key}：{pair.Value}", smallFont));
        doc.Add(new Paragraph(" "));
        doc.Add(new Paragraph(report.Summary, bodyFont));
        doc.Add(new Paragraph(" "));
        foreach (var section in report.Sections)
        {
            doc.Add(new Paragraph(section.Heading, headingFont));
            if (!string.IsNullOrWhiteSpace(section.Narrative))
                doc.Add(new Paragraph(section.Narrative, smallFont));
            foreach (var table in section.Tables)
            {
                doc.Add(new Paragraph(table.Title, bodyFont));
                var columns = Math.Max(1, table.Columns.Count);
                var pdf = new PdfPTable(columns)
                {
                    WidthPercentage = 100,
                    HeaderRows = 1,
                    SpacingBefore = 4,
                    SpacingAfter = 8
                };
                foreach (var column in table.Columns)
                    pdf.AddCell(new PdfPCell(new Phrase(column, bodyFont))
                    {
                        BackgroundColor = new BaseColor(235, 238, 242),
                        Padding = 4
                    });
                foreach (var row in table.Rows)
                {
                    for (var i = 0; i < columns; i++)
                        pdf.AddCell(new PdfPCell(new Phrase(i < row.Count ? row[i] : string.Empty, smallFont))
                        {
                            Padding = 3
                        });
                }
                doc.Add(pdf);
            }
        }
        doc.Close();
        return output.ToArray();
    }

    private static string ResolveChineseFont()
    {
        foreach (var candidate in new[]
                 {
                     @"C:\Windows\Fonts\msyh.ttc,0",
                     @"C:\Windows\Fonts\simhei.ttf",
                     @"C:\Windows\Fonts\simsun.ttc,0"
                 })
        {
            var path = candidate.Split(',')[0];
            if (File.Exists(path)) return candidate;
        }
        throw new InvalidOperationException("未找到中文字体（msyh.ttc / simhei.ttf / simsun.ttc），无法生成 PDF");
    }

    private static string Clean(string? value)
        => (value ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Replace("|", "\\|").Trim();

    private static string SafeFileName(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var clean = new string((value ?? "report").Where(c => !invalid.Contains(c)).ToArray());
        return string.IsNullOrWhiteSpace(clean) ? "report" : clean[..Math.Min(clean.Length, 120)];
    }
}
