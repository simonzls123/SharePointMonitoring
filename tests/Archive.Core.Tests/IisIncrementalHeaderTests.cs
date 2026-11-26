using System;
using System.IO;
using Archive.Core.Access;

namespace Archive.Core.Tests;

/// <summary>
/// 现场事故（2026-09-22）：IIS 访问采集改增量读取后**静默采集不到任何数据**。
///
/// 根因：`IisLogIncrementalReader.ReadBatch` 从游标偏移继续读，批次里不含文件开头的
/// `#Fields:` 行；调用方只在"批次里看到头"时才设定字段表，于是每个增量批次都被当成
/// "头解析前的行"整批跳过。采集器日志表现得像在正常跑
/// （`新增行=718 接受=0 噪声=0 他站=0 非文档=0`），实际一条都没入库。
///
/// 这组测试锁住两件事：
///  1) `TryReadHeader` 能从文件开头取出字段表（与批次无关）；
///  2) **模拟增量场景**：先读完整个文件（游标推进到 EOF），再追加新行并只读"新增部分"，
///     这次拿到的批次里没有头 —— 必须仍能解析出访问事件。
/// </summary>
public class IisIncrementalHeaderTests
{
    private const string Header =
        "#Software: Microsoft Internet Information Services 10.0\n" +
        "#Version: 1.0\n" +
        "#Date: 2026-09-22 09:00:00\n" +
        "#Fields: date time s-ip cs-method cs-uri-stem cs-uri-query s-port cs-username c-ip cs(User-Agent) sc-status sc-substatus sc-win32-status time-taken\n";

    private static string DataLine(string time, string stem, int status = 200)
        => $"2026-09-22 {time} 192.0.2.3 GET {stem} - 80 - 192.0.2.19 Mozilla/5.0+(Windows) {status} 0 0 15\n";

    private static string NewTempLog()
    {
        var path = Path.Combine(Path.GetTempPath(), "iis-" + Guid.NewGuid().ToString("N") + ".log");
        File.WriteAllText(path, Header + DataLine("09:00:00", "/sites/ArchTest01/Shared%20Documents/a.docx") + DataLine("09:00:01", "/sites/ArchTest01/Shared%20Documents/b.docx"));
        return path;
    }

    [Fact]
    public void TryReadHeader_ReadsFieldsEvenWhenBatchStartsMidFile()
    {
        var path = NewTempLog();
        try
        {
            var fields = IisLogIncrementalReader.TryReadHeader(path);
            Assert.NotNull(fields);
            Assert.Equal("cs-uri-stem", fields![4]);
            Assert.Equal("time-taken", fields![^1]);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void IncrementalBatch_WithoutHeaderInBatch_StillParsesAppendedLines()
    {
        var path = NewTempLog();
        try
        {
            // 第一轮：从头读（包含头），游标推进到 EOF
            var first = IisLogIncrementalReader.ReadBatch(path, 0, 0);
            var fieldsFirst = IisLogIncrementalReader.TryReadHeader(path);
            Assert.Equal(first.FileLength, first.NewOffset);
            Assert.NotNull(fieldsFirst);

            // 追加新行（模拟 IIS 继续写日志）
            File.AppendAllText(path, DataLine("09:05:00", "/sites/ArchTest01/Shared%20Documents/c.docx"));

            // 第二轮：只读新增部分 —— 批次里**没有** #Fields 行（这就是现场缺陷）
            var second = IisLogIncrementalReader.ReadBatch(path, first.NewOffset, 0);
            Assert.Single(second.Lines);
            Assert.DoesNotContain("#Fields", second.Lines[0]);
            Assert.False(IisAccessLogParser.TryParseHeader(second.Lines[0], out _), "批次里不应含头，测试前提成立");

            // 关键：用 TryReadHeader 取头后必须能解析出访问事件
            var events = 0;
            foreach (var line in second.Lines)
            {
                if (!IisAccessLogParser.TryParseLine(line, fieldsFirst!, out var ev) || ev == null) continue;
                events++;
                Assert.Equal("/sites/ArchTest01/Shared Documents/c.docx", Uri.UnescapeDataString(ev.UriStem));
            }
            Assert.Equal(1, events);

            // 反证：如果沿用"批次内找头"的旧实现，这里恒为 0（即现场症状）
            string[]? fieldsFromBatchOnly = null;
            var eventsWithOldBehaviour = 0;
            foreach (var line in second.Lines)
            {
                if (fieldsFromBatchOnly == null)
                {
                    if (IisAccessLogParser.TryParseHeader(line, out var h)) fieldsFromBatchOnly = h;
                    continue;
                }
                if (IisAccessLogParser.TryParseLine(line, fieldsFromBatchOnly, out var ev2) && ev2 != null) eventsWithOldBehaviour++;
            }
            Assert.Equal(0, eventsWithOldBehaviour);
        }
        finally { File.Delete(path); }
    }
}
