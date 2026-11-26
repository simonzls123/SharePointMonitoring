using System.Net;
using System.Text;
using System.Text.Json;
using Archive.Core.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Monitoring.Infrastructure;
using Monitoring.Infrastructure.Entities;
using Xunit.Abstractions;

namespace Monitoring.Api.Tests;

/// <summary>
/// PRD v3 R12：到期处置必须"标记到期 → 人工/审批显式确认 → 删除"，且法务保全优先。
/// </summary>
public class ArchiveDispositionTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;
    private readonly ITestOutputHelper _output;
    public ArchiveDispositionTests(CustomWebApplicationFactory factory, ITestOutputHelper output)
    { _factory = factory; _output = output; }

    private static HttpRequestMessage Req(HttpMethod m, string url, string? body = null, bool admin = true)
    {
        var r = new HttpRequestMessage(m, url);
        if (body != null) r.Content = new StringContent(body, Encoding.UTF8, "application/json");
        if (admin) r.Headers.Add("X-Role", "SystemAdmin");
        r.Headers.Add("X-User", "domain\\compliance1");
        return r;
    }

    private static string Sfx() => Guid.NewGuid().ToString("N").Substring(0, 8);

    /// <summary>造一条已归档 + 已到期的项（含真实归档存储内容）。</summary>
    private async Task<string> SeedExpiredAsync(bool legalHold = false, bool dedupShared = false)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MonitoringDbContext>();
        var storage = scope.ServiceProvider.GetRequiredService<IArchiveStorage>();
        var archiveId = "ARC-DISP-" + Sfx();

        using (var staging = await storage.OpenStagingWriteAsync(archiveId))
            await staging.WriteAsync(Encoding.UTF8.GetBytes("disposition payload"));
        Assert.True(await storage.CommitAsync(archiveId));

        var sha = "sha-" + archiveId;
        db.ArchiveItems.Add(new ArchiveItem
        {
            ArchiveId = archiveId, SiteUrl = "https://disp.contoso.local/sites/A",
            OriginalUrl = "/sites/A/Shared Documents/" + archiveId + ".bin", FileName = archiveId + ".bin",
            FileLength = 19, Sha256 = sha, Status = "Expired",
            ArchivedAt = DateTime.UtcNow.AddYears(-8), ExpireAt = DateTime.UtcNow.AddDays(-1),
            LegalHoldUntil = legalHold ? DateTime.UtcNow.AddYears(1) : null,
            // 去重主副本（canonical）不是副本自身 → IsDeduplicated=false；共享内容靠 ArchiveContentRef.RefCount 判定
            IsDeduplicated = false,
            ShortcutUrl = "/sites/A/Shared Documents/" + archiveId + ".bin"
        });
        if (dedupShared)
            db.ArchiveContentRefs.Add(new ArchiveContentRef
            { Sha256 = sha, CanonicalArchiveId = archiveId, CanonicalStoragePath = "", FileLength = 19, RefCount = 3, FirstSeenAt = DateTime.UtcNow, LastSeenAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
        return archiveId;
    }

    private async Task CleanupAsync(params string[] archiveIds)
    {
        // 数组不能出现在 EF 查询的 Contains 里（.NET 10 → ReadOnlySpan.Contains，EF 抛 TypeLoadException）
        var arcList = archiveIds.ToList();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MonitoringDbContext>();
        var items = await db.ArchiveItems.Where(i => arcList.Contains(i.ArchiveId)).ToListAsync();
        db.ArchiveEvents.RemoveRange(await db.ArchiveEvents.Where(e => e.ArchiveId != null && arcList.Contains(e.ArchiveId)).ToListAsync());
        db.ArchiveItems.RemoveRange(items);
        var shas = items.Where(i => i.Sha256 != null).Select(i => i.Sha256!).ToList();
        db.ArchiveContentRefs.RemoveRange(await db.ArchiveContentRefs.Where(r => shas.Contains(r.Sha256)).ToListAsync());
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Pending_ListsExpiredItems_AndExcludesLegalHold()
    {
        var open = await SeedExpiredAsync();
        var held = await SeedExpiredAsync(legalHold: true);
        var client = _factory.CreateClient();

        using var doc = JsonDocument.Parse(await client.GetStringAsync("/api/archive/disposition/pending?take=500"));
        var items = doc.RootElement.GetProperty("items").EnumerateArray()
            .Select(i => i.GetProperty("archiveId").GetString()).ToList();

        Assert.Contains(open, items);
        Assert.DoesNotContain(held, items);                          // 法务保全不列入
        Assert.True(doc.RootElement.GetProperty("heldByLegalHold").GetInt32() >= 1);
        Assert.Equal("DELETE", doc.RootElement.GetProperty("confirmPhrase").GetString());

        await CleanupAsync(open, held);
    }

    [Fact]
    public async Task Execute_WithoutConfirm_IsRejected()
    {
        var id = await SeedExpiredAsync();
        var client = _factory.CreateClient();
        var body = JsonSerializer.Serialize(new { archiveIds = new[] { id }, confirm = "yes" });

        var resp = await client.SendAsync(Req(HttpMethod.Post, "/api/archive/disposition/execute", body));
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MonitoringDbContext>();
        Assert.Equal("Expired", (await db.ArchiveItems.SingleAsync(i => i.ArchiveId == id)).Status);

        await CleanupAsync(id);
    }

    [Fact]
    public async Task Execute_WithConfirm_DisposesItem_AndRemovesStorage()
    {
        var id = await SeedExpiredAsync();
        var client = _factory.CreateClient();
        var body = JsonSerializer.Serialize(new { archiveIds = new[] { id }, confirm = "DELETE" });

        using var doc = JsonDocument.Parse(await (await client.SendAsync(Req(HttpMethod.Post, "/api/archive/disposition/execute", body))).Content.ReadAsStringAsync());
        Assert.Equal(1, doc.RootElement.GetProperty("disposed").GetInt32());

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MonitoringDbContext>();
        var storage = scope.ServiceProvider.GetRequiredService<IArchiveStorage>();
        Assert.Equal("Disposed", (await db.ArchiveItems.SingleAsync(i => i.ArchiveId == id)).Status);
        Assert.False(await storage.ExistsAsync(id));
        Assert.True(await db.ArchiveEvents.AnyAsync(e => e.ArchiveId == id && e.EventType == "Disposed"));

        await CleanupAsync(id);
    }

    [Fact]
    public async Task Execute_LegalHold_IsSkipped()
    {
        var id = await SeedExpiredAsync(legalHold: true);
        var client = _factory.CreateClient();
        var body = JsonSerializer.Serialize(new { archiveIds = new[] { id }, confirm = "DELETE" });

        using var doc = JsonDocument.Parse(await (await client.SendAsync(Req(HttpMethod.Post, "/api/archive/disposition/execute", body))).Content.ReadAsStringAsync());
        Assert.Equal(0, doc.RootElement.GetProperty("disposed").GetInt32());
        Assert.Equal(1, doc.RootElement.GetProperty("held").GetInt32());

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MonitoringDbContext>();
        Assert.Equal("Expired", (await db.ArchiveItems.SingleAsync(i => i.ArchiveId == id)).Status);   // 保全优先，未处置

        await CleanupAsync(id);
    }

    [Fact]
    public async Task Execute_SharedDedupContent_IsDeferred()
    {
        var id = await SeedExpiredAsync(dedupShared: true);
        var client = _factory.CreateClient();
        var body = JsonSerializer.Serialize(new { archiveIds = new[] { id }, confirm = "DELETE" });

        using var doc = JsonDocument.Parse(await (await client.SendAsync(Req(HttpMethod.Post, "/api/archive/disposition/execute", body))).Content.ReadAsStringAsync());
        Assert.Equal(0, doc.RootElement.GetProperty("disposed").GetInt32());
        Assert.Equal(1, doc.RootElement.GetProperty("deferred").GetInt32());

        await CleanupAsync(id);
    }

    [Fact]
    public async Task Execute_RequiresSystemAdmin()
    {
        var id = await SeedExpiredAsync();
        var client = _factory.CreateClient();
        var body = JsonSerializer.Serialize(new { archiveIds = new[] { id }, confirm = "DELETE" });
        var resp = await client.SendAsync(Req(HttpMethod.Post, "/api/archive/disposition/execute", body, admin: false));
        Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
        await CleanupAsync(id);
    }
}
