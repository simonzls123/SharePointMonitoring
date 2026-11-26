using Monitoring.Domain.Aggregation;
using Monitoring.Domain.Collection;
using Monitoring.Domain.Enums;
using Monitoring.Domain.Models;

namespace Monitoring.Domain.Tests;

public sealed class UserActivityAggregationTests
{
    [Theory]
    [InlineData("PROPFIND", "Microsoft-WebDAV-MiniRedir/10.0", "WindowsWebDav", true, false)]
    [InlineData("GET", "PnP.PowerShell/2.4", "PnPPowerShell", false, true)]
    [InlineData("GET", "python-requests/2.32", "ScriptClient", false, true)]
    [InlineData("GET", "Mozilla/5.0 Chrome/126", "Browser", false, false)]
    public void ClientClassifier_IdentifiesKnownTools(string method, string userAgent, string family, bool webDav, bool automation)
    {
        var result = ClientActivityClassifier.Classify(new IisLogRecord { Method = method, UserAgent = userAgent, UriStem = "/sites/x/a.docx" });
        Assert.Equal(family, result.Family);
        Assert.Equal(webDav, result.IsWebDav);
        Assert.Equal(automation, result.IsAutomation);
    }

    [Fact]
    public void Aggregator_CountsEveryRecordedStatus_Including401404And500()
    {
        var aggregator = new IncrementalUserActivityAggregator(9);
        var statuses = new[] { 200, 401, 404, 500 };
        foreach (var status in statuses)
        {
            aggregator.Add(new IisLogRecord
            {
                RequestTimeUtc = new DateTime(2026, 8, 6, 10, 1, 0, DateTimeKind.Utc),
                Method = "GET", UriStem = "/sites/finance/Home.aspx", Username = "domain\\alice", ClientIp = "192.0.2.22",
                UserAgent = "Mozilla/5.0", StatusCode = status, BytesSent = 100,
                SiteCollectionId = 7, WebApplicationId = 1, Action = "PageView",
                Classification = new RequestClassification(RequestType.Page, RequestTag.None)
            });
        }

        var row = Assert.Single(aggregator.FlushAll());
        Assert.Equal(4, row.RequestCount);
        Assert.Equal(1, row.SuccessCount);
        Assert.Equal(3, row.FailureCount);
        Assert.Equal(2, row.Error4xxCount); // 401 与 404 都计入
        Assert.Equal(1, row.Error5xxCount);
        Assert.Equal(400, row.BytesSent);
    }

    [Fact]
    public void Aggregator_ClassifiesWebDavWrite()
    {
        var aggregator = new IncrementalUserActivityAggregator(9);
        aggregator.Add(new IisLogRecord
        {
            RequestTimeUtc = DateTime.UtcNow, Method = "PUT", UriStem = "/sites/x/a.docx", Username = "domain\\u",
            ClientIp = "192.0.2.22", UserAgent = "Microsoft-WebDAV-MiniRedir/10.0", StatusCode = 201,
            Action = "Upload", Classification = new RequestClassification(RequestType.Document, RequestTag.None)
        });

        var row = Assert.Single(aggregator.FlushAll());
        Assert.True(row.IsWebDav);
        Assert.Equal("WindowsWebDav", row.ClientFamily);
        Assert.Equal("WebDavWrite", row.ActionGroup);
        Assert.Equal(1, row.WriteOperationCount);
        Assert.Equal(1, row.WebDavOperationCount);
    }
}
