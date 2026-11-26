using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Monitoring.Api.Controllers;
using Monitoring.Api.Services;

namespace Monitoring.Api.Tests;

public class DocPreviewFastViewerTests
{
    [Fact]
    public async Task CreateSession_ParsesFastViewerAndKeepsOfficeFallback()
    {
        var client = NewClient("""
            {
              "token": "REPLACE_WITH_SECRET",
              "viewerUrl": "/s/REPLACE_WITH_SECRET",
              "fastViewerUrl": "/fast/REPLACE_WITH_SECRET",
              "editorUrl": "/e/REPLACE_WITH_SECRET"
            }
            """);

        var result = await client.CreateSessionAsync(
            "large.xlsx", "http://center/source", null, "user", "view", CancellationToken.None);

        Assert.True(result.Ok);
        Assert.Equal("http://preview.local:8090/fast/REPLACE_WITH_SECRET", result.FastViewerUrl);
        Assert.Equal("http://preview.local:8090/s/REPLACE_WITH_SECRET", result.ViewerUrl);
        Assert.Equal("http://preview.local:8090/e/REPLACE_WITH_SECRET", result.EditorUrl);
    }

    [Fact]
    public async Task CreateSession_AcceptsLegacyResponseWithoutFastViewer()
    {
        var client = NewClient("""
            {
              "token": "REPLACE_WITH_SECRET",
              "viewerUrl": "/s/REPLACE_WITH_SECRET"
            }
            """);

        var result = await client.CreateSessionAsync(
            "legacy.doc", "http://center/source", null, "user", "view", CancellationToken.None);

        Assert.True(result.Ok);
        Assert.Null(result.FastViewerUrl);
        Assert.Equal("http://preview.local:8090/s/REPLACE_WITH_SECRET", result.ViewerUrl);
    }

    [Fact]
    public void EmbeddedOpenPage_PrefersFastViewerOnlyInReadOnlyMode()
    {
        var session = new DocPreviewSessionResult(
            true,
            "http://preview.local/s/token",
            "http://preview.local/fast/token",
            "http://preview.local/e/token",
            "token",
            null,
            null);

        Assert.Equal(
            "http://preview.local/fast/token",
            ArchiveItemController.SelectEmbeddedUrl(session, editMode: false));
        Assert.Equal(
            "http://preview.local/e/token",
            ArchiveItemController.SelectEmbeddedUrl(session, editMode: true));
    }

    private static ArchiveDocPreviewClient NewClient(string responseJson) =>
        new(
            new HttpClient(new JsonResponseHandler(responseJson)),
            Options.Create(new DocPreviewOptions
            {
                Enabled = true,
                BaseUrl = "http://preview.local:8090",
                ApiKey = "test-key",
                PublicBaseUrl = "http://center.local"
            }),
            NullLogger<ArchiveDocPreviewClient>.Instance);

    private sealed class JsonResponseHandler(string responseJson) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created)
            {
                Content = new StringContent(responseJson, Encoding.UTF8, "application/json")
            });
        }
    }
}
