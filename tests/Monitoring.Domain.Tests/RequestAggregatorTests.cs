using Monitoring.Domain.Aggregation;
using Monitoring.Domain.Enums;
using Monitoring.Domain.Models;

namespace Monitoring.Domain.Tests;

public class RequestAggregatorTests
{
    private readonly RequestAggregator _aggregator = new();

    private static IisLogRecord Page(DateTime t, int ms, int status, string user, long bytes = 1000) => new()
    {
        RequestTimeUtc = t,
        UriStem = "/sites/finance/Pages/default.aspx",
        TimeTakenMs = ms,
        StatusCode = status,
        Username = user,
        BytesSent = bytes,
        SiteCollectionId = 1,
        WebApplicationId = 10,
        Classification = new RequestClassification(RequestType.Page, RequestTag.None)
    };

    [Fact]
    public void Aggregate_GroupsBySiteAndType_ComputesMetrics()
    {
        var baseT = new DateTime(2026, 5, 31, 10, 2, 0, DateTimeKind.Utc);
        var records = new[]
        {
            Page(baseT, 100, 200, "u1"),
            Page(baseT.AddSeconds(30), 200, 200, "u2"),
            Page(baseT.AddSeconds(60), 300, 500, "u1"),
        };

        var summaries = _aggregator.Aggregate(records, serverId: 99, environmentId: 1);

        var page = Assert.Single(summaries);
        Assert.Equal(new DateTime(2026, 5, 31, 10, 0, 0, DateTimeKind.Utc), page.BucketStart);
        Assert.Equal(1, page.SiteCollectionId);
        Assert.Equal(10, page.WebApplicationId);
        Assert.Equal(99, page.ServerId);
        Assert.Equal(RequestType.Page, page.RequestType);
        Assert.Equal(3, page.RequestCount);
        Assert.Equal(1, page.Error5xxCount);
        Assert.Equal(3000, page.BytesSent);
        Assert.Equal(2, page.UniqueUserCount);
        Assert.Equal(300, page.MaxMs);
        Assert.Equal(200, page.AvgMs);
        Assert.Equal(300, page.P95Ms);
    }

    [Fact]
    public void Aggregate_SeparatesRequestTypes()
    {
        var baseT = new DateTime(2026, 5, 31, 10, 2, 0, DateTimeKind.Utc);
        var staticReq = new IisLogRecord
        {
            RequestTimeUtc = baseT,
            UriStem = "/_layouts/15/sp.js",
            TimeTakenMs = 5,
            StatusCode = 200,
            SiteCollectionId = 1,
            WebApplicationId = 10,
            Classification = new RequestClassification(RequestType.Static, RequestTag.None)
        };

        var summaries = _aggregator.Aggregate(new[] { Page(baseT, 100, 200, "u1"), staticReq }, serverId: 99);
        Assert.Equal(2, summaries.Count);

        var staticSummary = summaries.Single(s => s.RequestType == RequestType.Static);
        Assert.Equal(0, staticSummary.P95Ms); // 静态资源不纳入分位
        Assert.Equal(1, staticSummary.RequestCount);
    }

    [Fact]
    public void Aggregate_SeparatesTimeBuckets()
    {
        var b1 = new DateTime(2026, 5, 31, 10, 2, 0, DateTimeKind.Utc);
        var b2 = new DateTime(2026, 5, 31, 10, 7, 0, DateTimeKind.Utc);
        var summaries = _aggregator.Aggregate(new[] { Page(b1, 100, 200, "u1"), Page(b2, 100, 200, "u1") }, serverId: 1);
        Assert.Equal(2, summaries.Count);
    }
}
