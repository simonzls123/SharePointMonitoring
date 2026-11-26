using Monitoring.Domain.Collection;
using Monitoring.Domain.Enums;
using Monitoring.Domain.Models;

namespace Monitoring.Domain.Tests;

/// <summary>
/// #1 声明用户名归一化 + 401 握手过滤；#2 用户动作识别。
/// 用例取自真实 SP2019 日志（WIN-BTK47LMFDFJ）观察到的格式。
/// </summary>
public class ClaimsUserNormalizerTests
{
    [Theory]
    [InlineData("0#.w|insight\\EXAMPLE", "insight\\EXAMPLE")]      // 真实内容站点格式
    [InlineData("i:0#.w|insight\\EXAMPLE", "insight\\EXAMPLE")]
    [InlineData("CONTOSO\\svc-monitoring", "CONTOSO\\svc-monitoring")] // 真实管理中心格式，原样
    [InlineData("i:0#.f|membership|alice", "alice")]            // FBA
    [InlineData("i:05.t|adfs|[email protected]", "[email protected]")]  // SAML
    [InlineData("-", null)]                                      // 匿名/未认证
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Normalize_StripsClaimsPrefix(string? raw, string? expected)
    {
        Assert.Equal(expected, ClaimsUserNormalizer.Normalize(raw));
    }

    [Theory]
    [InlineData("0#.w|insight\\EXAMPLE", true)]
    [InlineData("i:0#.w|insight\\EXAMPLE", true)]
    [InlineData("CONTOSO\\svc-monitoring", false)]
    [InlineData("-", false)]
    public void IsClaimsEncoded_Detects(string raw, bool expected)
        => Assert.Equal(expected, ClaimsUserNormalizer.IsClaimsEncoded(raw));
}

public class RequestActionTests
{
    private static IisLogRecord Rec(string method, string stem, string? query = null)
        => new() { Method = method, UriStem = stem, UriQuery = query };

    [Theory]
    // 下载
    [InlineData("GET", "/_layouts/15/download.aspx", "SourceUrl=/sites/x/a.docx", "Download")]
    [InlineData("GET", "/_api/web/GetFileByServerRelativeUrl('/sites/x/a.docx')/$value", null, "Download")]
    [InlineData("GET", "/sites/x/Shared Documents/report.pdf", null, "Download")]
    // 上传 / WebDAV
    [InlineData("PUT", "/sites/x/Shared Documents/a.docx", null, "Upload")]
    [InlineData("POST", "/_api/web/GetFolderByServerRelativeUrl('Docs')/Files/add", "url='a.docx'", "Upload")]
    [InlineData("DELETE", "/sites/x/Shared Documents/a.docx", null, "Delete")]
    [InlineData("LOCK", "/sites/x/Shared Documents/a.docx", null, "Lock")]
    [InlineData("MOVE", "/sites/x/Shared Documents/a.docx", null, "MoveCopy")]
    [InlineData("PROPFIND", "/sites/x/Shared Documents", null, "WebDavBrowse")]
    // 搜索 / CSOM / Project Server（真实 PWA 环境）
    [InlineData("GET", "/_api/search/query", "querytext='budget'", "Search")]
    [InlineData("POST", "/_vti_bin/client.svc/ProcessQuery", null, "CsomCall")]
    [InlineData("POST", "/sites/PWA/_vti_bin/PSI/ProjectServer.svc", null, "ProjectServerOp")]
    // 读写 API、页面、静态
    [InlineData("GET", "/_vti_bin/client.svc/SP.Web.GetContextWebThemeData", "lcid=2052", "ApiRead")]
    [InlineData("POST", "/sites/x/_api/web/lists/getbytitle('T')/items", null, "ApiWrite")]
    [InlineData("GET", "/sites/x/SitePages/Home.aspx", null, "PageView")]
    [InlineData("GET", "/_layouts/15/sp.js", null, "Static")]
    public void ResolveAction_MapsMethodAndUrl(string method, string stem, string? query, string expected)
    {
        Assert.Equal(expected, RequestClassifier.ResolveAction(Rec(method, stem, query)));
    }

    [Fact]
    public void Classify_401_NotCountedAs4xxError()
    {
        var c = new RequestClassifier();
        var r401 = c.Classify(new IisLogRecord { UriStem = "/sites/x/default.aspx", StatusCode = 401 });
        Assert.False(r401.HasTag(RequestTag.Error4xx)); // 401 握手不算错误

        var r403 = c.Classify(new IisLogRecord { UriStem = "/sites/x/default.aspx", StatusCode = 403 });
        Assert.True(r403.HasTag(RequestTag.Error4xx));  // 403 仍算错误
    }
}
