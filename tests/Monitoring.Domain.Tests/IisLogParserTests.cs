using Monitoring.Domain.Collection;

namespace Monitoring.Domain.Tests;

public class IisLogParserTests
{
    private const string Header =
        "#Fields: date time s-ip cs-method cs-host cs-uri-stem cs-uri-query s-port cs-username c-ip cs(User-Agent) sc-status sc-substatus sc-win32-status sc-bytes cs-bytes time-taken";

    private const string DataLine =
        "2026-05-31 10:05:00 192.0.2.11 GET sp.contoso.local /sites/finance/Pages/default.aspx - 443 domain\\user1 192.0.2.24 Mozilla/5.0 200 0 0 12345 678 1500";

    [Fact]
    public void ParseFieldsHeader_MapsAllFields()
    {
        var parser = new IisLogParser();
        var map = parser.ParseFieldsHeader(Header);

        Assert.Equal(0, map["date"]);
        Assert.Equal(1, map["time"]);
        Assert.Equal(4, map["cs-host"]);
        Assert.Equal(5, map["cs-uri-stem"]);
        // cs(User-Agent) 应规范化为 cs-user-agent
        Assert.True(map.ContainsKey("cs-user-agent"));
        Assert.Equal(16, map["time-taken"]);
    }

    [Fact]
    public void TryParse_ParsesAllCoreFields()
    {
        var parser = new IisLogParser();
        var map = parser.ParseFieldsHeader(Header);

        var record = parser.TryParse(DataLine, map);

        Assert.NotNull(record);
        Assert.Equal(new DateTime(2026, 5, 31, 10, 5, 0, DateTimeKind.Utc), record!.RequestTimeUtc);
        Assert.Equal("GET", record.Method);
        Assert.Equal("sp.contoso.local", record.Host);
        Assert.Equal("/sites/finance/Pages/default.aspx", record.UriStem);
        Assert.Null(record.UriQuery); // "-" -> null
        Assert.Equal(443, record.Port);
        Assert.Equal("domain\\user1", record.Username);
        Assert.Equal("192.0.2.24", record.ClientIp);
        Assert.Equal("Mozilla/5.0", record.UserAgent);
        Assert.Equal(200, record.StatusCode);
        Assert.Equal(12345, record.BytesSent);
        Assert.Equal(678, record.BytesReceived);
        Assert.Equal(1500, record.TimeTakenMs);
    }

    [Fact]
    public void TryParse_SkipsCommentAndEmptyLines()
    {
        var parser = new IisLogParser();
        var map = parser.ParseFieldsHeader(Header);

        Assert.Null(parser.TryParse("#Software: IIS 10.0", map));
        Assert.Null(parser.TryParse("", map));
        Assert.Null(parser.TryParse("   ", map));
    }

    [Fact]
    public void IsFieldsHeader_DetectsHeader()
    {
        Assert.True(IisLogParser.IsFieldsHeader(Header));
        Assert.False(IisLogParser.IsFieldsHeader(DataLine));
        Assert.True(IisLogParser.IsCommentLine("#anything"));
        Assert.False(IisLogParser.IsCommentLine(DataLine));
    }

    [Fact]
    public void NormalizeFieldName_HandlesParenthesizedForm()
    {
        Assert.Equal("cs-user-agent", IisLogParser.NormalizeFieldName("cs(User-Agent)"));
        Assert.Equal("cs-host", IisLogParser.NormalizeFieldName("cs(Host)"));
        Assert.Equal("time-taken", IisLogParser.NormalizeFieldName("time-taken"));
    }
}
