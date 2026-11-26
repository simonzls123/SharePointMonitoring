using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using Monitoring.Api.Services;
using Xunit;

namespace Monitoring.Api.Tests;

/// <summary>
/// 现场缺陷回归（2026-09-23 真机浏览器 E2E）：编辑器保存出来的 docx 会把原包媒体再存一份
/// （实测 36 部件/17 图 → 79 部件/35 条媒体，5,045,500B → 10,034,253B，1.99x），
/// 而且被撑大的文件编辑器自己都打不开。中心在写回前做**保守剥离**：
/// 只删"包内没人引用、且与某个被引用件字节完全相同"的 media 副本；自检不通过就原样返回。
/// </summary>
public class OoxmlMediaNormalizerTests
{
    private static byte[] BuildDocx(
        (string Name, byte[] Bytes, bool Referenced)[] media,
        bool referenceTwoIdenticalMedia = false)
    {
        var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Add(string name, string text) => AddBytes(zip, name, Encoding.UTF8.GetBytes(text));

            Add("[Content_Types].xml",
                "<?xml version=\"1.0\"?><Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">" +
                "<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>" +
                "<Default Extension=\"png\" ContentType=\"image/png\"/>" +
                "<Override PartName=\"/word/document.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml\"/></Types>");
            Add("_rels/.rels",
                "<?xml version=\"1.0\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
                "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"word/document.xml\"/></Relationships>");

            var rels = new StringBuilder("<?xml version=\"1.0\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">");
            var doc = new StringBuilder("<?xml version=\"1.0\"?><w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><w:body>");
            var i = 0;
            foreach (var m in media)
            {
                i++;
                AddBytes(zip, "word/media/" + m.Name, m.Bytes);
                rels.Append($"<Relationship Id=\"rIdImg{i}\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/image\" Target=\"media/{m.Name}\"/>");
                if (m.Referenced || referenceTwoIdenticalMedia) doc.Append($"<w:p><w:r><w:drawing><wp:inline><a:graphic xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\"><a:blip r:embed=\"rIdImg{i}\"/></a:graphic></wp:inline></w:drawing></w:r></w:p>");
            }
            rels.Append("</Relationships>");
            doc.Append("</w:body></w:document>");
            Add("word/_rels/document.xml.rels", rels.ToString());
            Add("word/document.xml", doc.ToString());
        }
        return ms.ToArray();
    }

    private static void AddBytes(ZipArchive zip, string name, byte[] bytes)
    {
        var e = zip.CreateEntry(name, CompressionLevel.Optimal);
        using var s = e.Open();
        s.Write(bytes, 0, bytes.Length);
    }

    private static string[] Names(byte[] docx)
    {
        using var zip = new ZipArchive(new MemoryStream(docx), ZipArchiveMode.Read);
        return zip.Entries.Select(e => e.FullName).ToArray();
    }

    [Fact]
    public void Normalize_RemovesUnreferencedDuplicateMedia_KeepsReferenced()
    {
        var image = new byte[4096];
        new Random(7).NextBytes(image);
        // 两份内容完全相同：image1 被引用、image2 只是包内残留（编辑器重复打包的形态）
        var docx = BuildDocx(new[]
        {
            ("image1.png", image, true),
            ("image2.png", image, false)
        });

        var result = OoxmlMediaNormalizer.Normalize(docx);

        Assert.True(result.Changed);
        Assert.Equal(1, result.RemovedEntries);
        Assert.True(result.SavedBytes > 0);
        var names = Names(result.Content);
        Assert.Contains("word/media/image1.png", names);      // 被引用的保留
        Assert.DoesNotContain("word/media/image2.png", names); // 未被引用的重复项被剥离
        Assert.Contains("word/document.xml", names);           // 正文不动
    }

    [Fact]
    public void Normalize_KeepsDuplicate_WhenBothAreReferenced()
    {
        var image = new byte[2048];
        new Random(11).NextBytes(image);
        var docx = BuildDocx(new[]
        {
            ("image1.png", image, true),
            ("image2.png", image, true)   // 两个都被 document.xml 引用 → 不能删
        }, referenceTwoIdenticalMedia: true);

        var result = OoxmlMediaNormalizer.Normalize(docx);

        Assert.False(result.Changed);
        Assert.Equal(2, Names(result.Content).Count(n => n.StartsWith("word/media/")));
    }

    [Fact]
    public void Normalize_LeavesUniqueUnreferencedMediaAlone()
    {
        var a = new byte[1024]; new Random(1).NextBytes(a);
        var b = new byte[1024]; new Random(2).NextBytes(b);
        var docx = BuildDocx(new[]
        {
            ("image1.png", a, true),
            ("image2.png", b, false)   // 没人引用但内容唯一 → 保守不动
        });

        var result = OoxmlMediaNormalizer.Normalize(docx);

        Assert.False(result.Changed);
        Assert.Equal(2, Names(result.Content).Count(n => n.StartsWith("word/media/")));
    }

    [Fact]
    public void Normalize_NonOoxml_ReturnsUnchanged()
    {
        var junk = new byte[1024];
        new Random(3).NextBytes(junk);
        junk[0] = 0x50; junk[1] = 0x4B;    // 假装是 zip，但不是 OOXML
        var result = OoxmlMediaNormalizer.Normalize(junk);
        Assert.False(result.Changed);
        Assert.Same(junk, result.Content);
    }
}
