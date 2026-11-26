using System.Net;
using System.Text;
using System.Text.Json;
using Archive.Core.Abstractions;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Monitoring.Api.Services;
using Monitoring.Infrastructure;
using Monitoring.Infrastructure.Entities;
using Xunit.Abstractions;

namespace Monitoring.Api.Tests;

/// <summary>
/// PRD v3 R8/A20：归档内容的只读在线打开（inline/Range/HEAD）+ 打开审计 + 模块解析接口。
/// </summary>
public class ArchiveOpenApiTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;
    private readonly ITestOutputHelper _output;
    public ArchiveOpenApiTests(CustomWebApplicationFactory factory, ITestOutputHelper output)
    { _factory = factory; _output = output; }

    private static readonly (string, string) Agent = ("X-Agent-Token", "demo-agent-token");

    private static HttpRequestMessage Req(HttpMethod m, string url, string? user = "domain\\u1", string? body = null, bool agent = false)
    {
        var r = new HttpRequestMessage(m, url);
        if (body != null) r.Content = new StringContent(body, Encoding.UTF8, "application/json");
        if (user != null) r.Headers.Add("X-User", user);
        if (agent) r.Headers.Add(Agent.Item1, Agent.Item2);
        return r;
    }

    /// <summary>造一条已归档记录 + 归档存储里的真实字节。</summary>
    private async Task<(string ArchiveId, byte[] Content)> SeedArchivedAsync(string? originalUrl = null)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MonitoringDbContext>();
        var storage = scope.ServiceProvider.GetRequiredService<IArchiveStorage>();
        var archiveId = "ARC-OPEN-" + Guid.NewGuid().ToString("N").Substring(0, 8);
        var content = Encoding.UTF8.GetBytes("archived document bytes");

        using (var staging = await storage.OpenStagingWriteAsync(archiveId))
            await staging.WriteAsync(content);
        Assert.True(await storage.CommitAsync(archiveId));

        db.ArchiveItems.Add(new ArchiveItem
        {
            ArchiveId = archiveId, SiteUrl = "https://open.contoso.local/sites/A",
            OriginalUrl = originalUrl ?? "/sites/A/Shared Documents/report.docx",
            FileName = "report.docx", FileLength = content.Length, Sha256 = "deadbeef",
            Status = "Archived", ArchivedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync();
        return (archiveId, content);
    }

    [Fact]
    public async Task Open_ServesInlineReadOnly_AndWritesAudit()
    {
        var (archiveId, content) = await SeedArchivedAsync();
        var client = _factory.CreateClient();

        var resp = await client.SendAsync(Req(HttpMethod.Get, $"/api/archive/open/{archiveId}/report.docx"));
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal("inline", resp.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Equal("1", resp.Headers.GetValues("X-Archive-ReadOnly").Single());
        Assert.Equal(content, await resp.Content.ReadAsByteArrayAsync());

        // HEAD：只要头，不要体
        var head = await client.SendAsync(Req(HttpMethod.Head, $"/api/archive/open/{archiveId}/report.docx"));
        Assert.Equal(HttpStatusCode.OK, head.StatusCode);

        using var audits = JsonDocument.Parse(await client.GetStringAsync($"/api/archive/open-audit?archiveId={archiveId}"));
        var items = audits.RootElement.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(2, items.Count);                                   // GET + HEAD
        Assert.All(items, i => Assert.Equal("Allowed", i.GetProperty("result").GetString()));
        Assert.All(items, i => Assert.Equal("domain\\u1", i.GetProperty("actor").GetString()));
    }

    [Fact]
    public async Task Open_Anonymous_IsDeniedAndAudited()
    {
        var (archiveId, _) = await SeedArchivedAsync();
        var client = _factory.CreateClient();

        var resp = await client.SendAsync(Req(HttpMethod.Get, $"/api/archive/open/{archiveId}/report.docx", user: null));
        Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);

        using var audits = JsonDocument.Parse(await client.GetStringAsync($"/api/archive/open-audit?archiveId={archiveId}"));
        var row = Assert.Single(audits.RootElement.GetProperty("items").EnumerateArray());
        Assert.Equal("DeniedAnonymous", row.GetProperty("result").GetString());
    }

    [Fact]
    public async Task Open_UnknownArchive_IsNotFoundAndAudited()
    {
        var client = _factory.CreateClient();
        var resp = await client.SendAsync(Req(HttpMethod.Get, "/api/archive/open/ARC-NOT-EXIST/x.bin"));
        Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);

        using var audits = JsonDocument.Parse(await client.GetStringAsync("/api/archive/open-audit?archiveId=ARC-NOT-EXIST"));
        var row = Assert.Single(audits.RootElement.GetProperty("items").EnumerateArray());
        Assert.Equal("NotFound", row.GetProperty("result").GetString());
    }

    [Fact]
    public async Task OnlineOpenResolve_ReportsArchivedStateByUrl()
    {
        var url = $"/sites/A/Shared Documents/resolve-{Guid.NewGuid():N}.docx";
        var (archiveId, _) = await SeedArchivedAsync(url);
        var client = _factory.CreateClient();

        using var hit = JsonDocument.Parse(await client.GetStringAsync(
            $"/api/archive/online-open/resolve?siteUrl=https%3A%2F%2Fopen.contoso.local%2Fsites%2FA&url={Uri.EscapeDataString(url)}"));
        Assert.True(hit.RootElement.GetProperty("archived").GetBoolean());
        Assert.Equal(archiveId, hit.RootElement.GetProperty("archiveId").GetString());
        Assert.True(hit.RootElement.GetProperty("readOnly").GetBoolean());
        Assert.True(hit.RootElement.GetProperty("inline").GetBoolean());

        using var miss = JsonDocument.Parse(await client.GetStringAsync(
            "/api/archive/online-open/resolve?siteUrl=https%3A%2F%2Fopen.contoso.local%2Fsites%2FA&url=%2Fsites%2FA%2Fnot-archived.docx"));
        Assert.False(miss.RootElement.GetProperty("archived").GetBoolean());
    }

    [Fact]
    public async Task OnlineOpenDenied_IsRecordedInAudit()
    {
        var (archiveId, _) = await SeedArchivedAsync();
        var client = _factory.CreateClient();
        var body = JsonSerializer.Serialize(new { archiveId, method = "PUT", url = "/sites/A/Shared Documents/report.docx", actor = "domain\\u2" });

        var resp = await client.SendAsync(Req(HttpMethod.Post, "/api/archive/agent/online-open/denied", body: body, agent: true));
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        using var audits = JsonDocument.Parse(await client.GetStringAsync($"/api/archive/open-audit?archiveId={archiveId}"));
        var row = Assert.Single(audits.RootElement.GetProperty("items").EnumerateArray());
        Assert.Equal("DeniedWrite", row.GetProperty("result").GetString());
        Assert.Equal("PUT", row.GetProperty("method").GetString());
    }

    [Fact]
    public async Task BrowserOpenPage_EmbedsRustFastViewerForReadOnly()
    {
        var (archiveId, _) = await SeedArchivedAsync();
        var docPreview = new ArchiveDocPreviewClient(
            new HttpClient(new StaticJsonHandler("""
                {
                  "token": "fast-token",
                  "viewerUrl": "/s/fast-token",
                  "fastViewerUrl": "/fast/fast-token",
                  "editorUrl": "/e/fast-token"
                }
                """)),
            Options.Create(new DocPreviewOptions
            {
                Enabled = true,
                BaseUrl = "http://preview.local:8090",
                ApiKey = "test-key",
                PublicBaseUrl = "http://center.local"
            }),
            NullLogger<ArchiveDocPreviewClient>.Instance);

        using var factory = _factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<ArchiveDocPreviewClient>();
                services.AddSingleton(docPreview);
            }));
        using var client = factory.CreateClient();
        var request = Req(HttpMethod.Get, $"/api/archive/open/{archiveId}/report.docx");
        request.Headers.Accept.ParseAdd("text/html");

        var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("src=\"http://preview.local:8090/fast/fast-token\"", html);
        Assert.DoesNotContain("src=\"http://preview.local:8090/s/fast-token\"", html);
    }

    private sealed class StaticJsonHandler(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        }
    }
}
