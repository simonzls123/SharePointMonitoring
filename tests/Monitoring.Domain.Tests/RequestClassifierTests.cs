using Monitoring.Domain.Collection;
using Monitoring.Domain.Enums;
using Monitoring.Domain.Models;

namespace Monitoring.Domain.Tests;

public class RequestClassifierTests
{
    private readonly RequestClassifier _classifier = new();

    [Theory]
    [InlineData("/sites/finance/Pages/default.aspx", RequestType.Page)]
    [InlineData("/_layouts/15/start.aspx", RequestType.Page)]
    [InlineData("/_api/web/lists", RequestType.RestApi)]
    [InlineData("/_api/search/query?querytext='x'", RequestType.Search)]
    [InlineData("/sites/x/_layouts/15/osssearchresults.aspx", RequestType.Search)]
    [InlineData("/_vti_bin/client.svc/ProcessQuery", RequestType.CsomApi)]
    [InlineData("/_vti_bin/Lists.asmx", RequestType.SoapService)]
    [InlineData("/_layouts/15/sp.js", RequestType.Static)]
    [InlineData("/Style Library/style.css", RequestType.Static)]
    [InlineData("/favicon.ico", RequestType.Static)]
    [InlineData("/sites/x/Shared Documents/a.zip", RequestType.Document)]
    [InlineData("/sites/x/Shared Documents/report.pdf", RequestType.Document)]
    [InlineData("/sites/x/unknown", RequestType.Other)]
    public void ResolveType_ClassifiesByPriority(string uriStem, RequestType expected)
    {
        Assert.Equal(expected, RequestClassifier.ResolveType(uriStem));
    }

    [Fact]
    public void Classify_TagsLargeDownload()
    {
        var record = new IisLogRecord { UriStem = "/x/a.zip", BytesSent = 60L * 1024 * 1024, StatusCode = 200, SiteCollectionId = 1 };
        var c = _classifier.Classify(record);
        Assert.True(c.HasTag(RequestTag.LargeDownload));
    }

    [Fact]
    public void Classify_TagsOfficeClient()
    {
        var record = new IisLogRecord { UriStem = "/x/a.docx", UserAgent = "Microsoft+Office+Word+2016", StatusCode = 200, SiteCollectionId = 1 };
        var c = _classifier.Classify(record);
        Assert.True(c.HasTag(RequestTag.OfficeClient));
    }

    [Theory]
    [InlineData(404, RequestTag.Error4xx)]
    [InlineData(500, RequestTag.Error5xx)]
    [InlineData(503, RequestTag.Error5xx)]
    public void Classify_TagsHttpErrors(int status, RequestTag expectedTag)
    {
        var record = new IisLogRecord { UriStem = "/x/p.aspx", StatusCode = status, SiteCollectionId = 1 };
        var c = _classifier.Classify(record);
        Assert.True(c.HasTag(expectedTag));
    }

    [Fact]
    public void Classify_TagsSlowRequest()
    {
        var record = new IisLogRecord { UriStem = "/x/p.aspx", TimeTakenMs = 2500, StatusCode = 200, SiteCollectionId = 1 };
        var c = _classifier.Classify(record);
        Assert.True(c.HasTag(RequestTag.SlowRequest));
    }

    [Fact]
    public void Classify_401IsTaggedAndExcludedFromDynamicPercentile()
    {
        var record = new IisLogRecord
        {
            UriStem = "/x/p.aspx", StatusCode = 401, SiteCollectionId = 1
        };
        var c = _classifier.Classify(record);
        Assert.True(c.HasTag(RequestTag.Auth401));
        Assert.False(c.HasTag(RequestTag.Error4xx));
        Assert.False(c.IsCountableForPercentile);
    }

    [Fact]
    public void Classify_TagsUnmappedSite_WhenNoSiteId()
    {
        var record = new IisLogRecord { UriStem = "/x/p.aspx", StatusCode = 200, SiteCollectionId = null };
        var c = _classifier.Classify(record);
        Assert.True(c.HasTag(RequestTag.UnmappedSite));
    }

    [Fact]
    public void IsCountableForPercentile_ExcludesStaticAndLargeDownload()
    {
        var staticReq = new RequestClassification(RequestType.Static, RequestTag.None);
        var largeDl = new RequestClassification(RequestType.Document, RequestTag.LargeDownload);
        var page = new RequestClassification(RequestType.Page, RequestTag.None);

        Assert.False(staticReq.IsCountableForPercentile);
        Assert.False(largeDl.IsCountableForPercentile);
        Assert.True(page.IsCountableForPercentile);
    }
}
