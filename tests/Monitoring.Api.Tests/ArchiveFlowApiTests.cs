using System.Text;
using System.Text.Json;
using Archive.Core.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Monitoring.Infrastructure;

namespace Monitoring.Api.Tests;

/// <summary>
/// 归档闭环端到端 API 测试（验收 AC-16 候选、AC-17 归档、AC-18 占位、AC-19 还原）。
/// 扫描 → 审批 → 创建任务 → 执行归档 → 发起还原 → 执行还原。
/// </summary>
public class ArchiveFlowApiTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;
    public ArchiveFlowApiTests(CustomWebApplicationFactory factory) => _factory = factory;

    private static HttpRequestMessage Req(HttpMethod m, string url, string? body = null, params (string, string)[] headers)
    {
        var r = new HttpRequestMessage(m, url);
        if (body != null) r.Content = new StringContent(body, Encoding.UTF8, "application/json");
        foreach (var (k, v) in headers) r.Headers.Add(k, v);
        return r;
    }

    private static async Task<JsonDocument> Json(HttpResponseMessage r)
    {
        r.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await r.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task FullArchiveAndRestoreLifecycle()
    {
        var client = _factory.CreateClient();
        var admin = ("X-User", "domain\\sp.admin");

        // 1. 找到演示可执行策略
        using var policiesDoc = await Json(await client.GetAsync("/api/archive/policies"));
        var policyId = policiesDoc.RootElement.GetProperty("items").EnumerateArray()
            .First(p => p.GetProperty("name").GetString() == "演示可执行归档策略")
            .GetProperty("id").GetInt64();

        // 2. 扫描候选
        using var scanDoc = await Json(await client.SendAsync(Req(HttpMethod.Post, $"/api/archive/policies/{policyId}/scan", null, admin)));
        Assert.True(scanDoc.RootElement.GetProperty("created").GetInt32() >= 2);

        // 3. 取扫描产生的真实候选文件（区别于种子演示候选）
        using var candDoc = await Json(await client.GetAsync("/api/archive/candidates"));
        var archiveId = candDoc.RootElement.GetProperty("items").EnumerateArray()
            .First(x => x.GetProperty("fileName").GetString() == "quarterly-backup.zip")
            .GetProperty("archiveId").GetString()!;

        // 4. 审批
        (await client.SendAsync(Req(HttpMethod.Post, $"/api/archive/items/{archiveId}/approve", null, admin))).EnsureSuccessStatusCode();

        // 5. 创建归档任务
        using var jobDoc = await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/archive/jobs", $"{{\"archiveId\":\"{archiveId}\"}}", admin)));
        var jobId = jobDoc.RootElement.GetProperty("jobId").GetInt64();

        // 6. 执行归档
        using var execDoc = await Json(await client.SendAsync(Req(HttpMethod.Post, $"/api/archive/jobs/{jobId}/execute", null, admin)));
        var ok6 = execDoc.RootElement.GetProperty("success").GetBoolean();
        var code6 = execDoc.RootElement.TryGetProperty("code", out var c6) ? c6.GetString() : null;
        var msg6 = execDoc.RootElement.TryGetProperty("message", out var m6) ? m6.GetString() : null;
        Assert.True(ok6, $"归档执行失败 code={code6}, message={msg6}");
        Assert.Equal("Archived", execDoc.RootElement.GetProperty("status").GetString());
        Assert.False(string.IsNullOrEmpty(execDoc.RootElement.GetProperty("sha256").GetString()));
        Assert.False(string.IsNullOrEmpty(execDoc.RootElement.GetProperty("shortcutUrl").GetString()));

        // 7. 校验归档项状态
        using var itemDoc = await Json(await client.GetAsync($"/api/archive/items/{archiveId}"));
        Assert.Equal("Archived", itemDoc.RootElement.GetProperty("status").GetString());

        // 8. 发起还原
        using var restoreDoc = await Json(await client.SendAsync(Req(HttpMethod.Post, $"/api/archive/items/{archiveId}/restore", "{\"conflictMode\":\"Rename\"}", ("X-User", "domain\\u1"))));
        var restoreJobId = restoreDoc.RootElement.GetProperty("jobId").GetInt64();

        // 9. 执行还原
        using var restoreExec = await Json(await client.SendAsync(Req(HttpMethod.Post, $"/api/archive/jobs/{restoreJobId}/execute", null, ("X-User", "domain\\u1"))));
        Assert.True(restoreExec.RootElement.GetProperty("success").GetBoolean());
        Assert.Equal("Restored", restoreExec.RootElement.GetProperty("status").GetString());

        // 10. 最终状态 Restored
        using var finalItem = await Json(await client.GetAsync($"/api/archive/items/{archiveId}"));
        Assert.Equal("Restored", finalItem.RootElement.GetProperty("status").GetString());
    }

    [Fact]
    public async Task BatchApprove_And_Summary_Work()
    {
        var client = _factory.CreateClient();
        var admin = ("X-User", "domain\\sp.admin");

        // 用种子演示候选 ARC-DEMO-000001（不扫描共享策略，避免消耗其他用例依赖的候选）
        var body = "{\"archiveIds\":[\"ARC-DEMO-000001\"]}";
        using var approveDoc = await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/archive/items/batch-approve", body, admin)));
        Assert.Equal(1, approveDoc.RootElement.GetProperty("approved").GetArrayLength());

        // 成效报表可访问且结构正确（种子含一个已归档项 ARC-DEMO-000003）
        using var summaryDoc = await Json(await client.GetAsync("/api/archive/summary"));
        Assert.True(summaryDoc.RootElement.GetProperty("archivedCount").GetInt32() >= 1);
        Assert.True(summaryDoc.RootElement.TryGetProperty("reclaimedSourceGb", out _));
    }

    [Fact]
    public async Task JobProgress_RequiresToken_AndPersistsProgress()
    {
        var client = _factory.CreateClient();
        var admin = ("X-User", "domain\\sp.admin");
        var agent = ("X-Agent-Token", "demo-agent-token");
        const string archiveId = "ARC-DEMO-000002"; // 种子演示候选，未被其它用例使用

        // 审批 + 创建任务
        (await client.SendAsync(Req(HttpMethod.Post, $"/api/archive/items/{archiveId}/approve", null, admin))).EnsureSuccessStatusCode();
        using var jobDoc = await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/archive/jobs", $"{{\"archiveId\":\"{archiveId}\"}}", admin)));
        var jobId = jobDoc.RootElement.GetProperty("jobId").GetInt64();
        using var claimDoc = await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/archive/agent/jobs/claim",
            "{\"agentId\":\"TEST-AGENT\",\"leaseSeconds\":300,\"max\":1}", agent)));
        Assert.Equal(jobId, claimDoc.RootElement.GetProperty("jobId").GetInt64());
        var claimVersion = claimDoc.RootElement.GetProperty("claimVersion").GetInt32();
        var progressBody = $"{{\"agentId\":\"TEST-AGENT\",\"claimVersion\":{claimVersion},\"bytesProcessed\":12345,\"note\":\"已处理 12KB\"}}";

        // 无 Token 上报进度 → 401
        var unauthorized = await client.SendAsync(Req(HttpMethod.Post, $"/api/archive/agent/jobs/{jobId}/progress", progressBody));
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, unauthorized.StatusCode);

        // 带 Token 上报进度 → 落库
        (await client.SendAsync(Req(HttpMethod.Post, $"/api/archive/agent/jobs/{jobId}/progress", progressBody, agent))).EnsureSuccessStatusCode();

        using var job = await Json(await client.GetAsync($"/api/archive/jobs/{jobId}"));
        Assert.Equal(12345, job.RootElement.GetProperty("bytesProcessed").GetInt64());
        Assert.Equal("已处理 12KB", job.RootElement.GetProperty("progressNote").GetString());
        Assert.NotEqual(JsonValueKind.Null, job.RootElement.GetProperty("lastProgressAt").ValueKind);

        // 不存在的任务 → 404
        var notFound = await client.SendAsync(Req(HttpMethod.Post, "/api/archive/agent/jobs/999999/progress", progressBody, agent));
        Assert.Equal(System.Net.HttpStatusCode.NotFound, notFound.StatusCode);
    }

    [Fact]
    public async Task OpenArchivedContent_RequiresUser_AndStreamsStoredBytes()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = factory.CreateClient();
        var admin = ("X-User", "domain\\sp.admin");
        var (archiveId, jobId) = await CreateQuarterlyArchiveJobAsync(client);

        using var execDoc = await Json(await client.SendAsync(Req(HttpMethod.Post, $"/api/archive/jobs/{jobId}/execute", null, admin)));
        Assert.True(execDoc.RootElement.GetProperty("success").GetBoolean());

        var anonymous = await client.GetAsync($"/api/archive/open/{archiveId}/quarterly-backup.zip");
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, anonymous.StatusCode);
        var challenges = string.Join(",", anonymous.Headers.WwwAuthenticate.Select(x => x.Scheme));
        Assert.Contains("Negotiate", challenges);
        Assert.Contains("NTLM", challenges);

        var allowed = await client.SendAsync(Req(HttpMethod.Get, $"/api/archive/open/{archiveId}/quarterly-backup.zip", null, ("X-User", "domain\\u1")));
        allowed.EnsureSuccessStatusCode();
        Assert.Equal("application/zip", allowed.Content.Headers.ContentType?.MediaType);
        var bytes = await allowed.Content.ReadAsByteArrayAsync();
        Assert.Equal(64 * 1024, bytes.Length);
        Assert.True(bytes.All(b => b == (byte)'Z'));
    }

    [Fact]
    public async Task CreateArchiveJob_ReturnsExistingActiveJob_ForDuplicateRequests()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = factory.CreateClient();
        var admin = ("X-User", "domain\\sp.admin");
        var (archiveId, jobId) = await CreateQuarterlyArchiveJobAsync(client);

        using var duplicateDoc = await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/archive/jobs", $"{{\"archiveId\":\"{archiveId}\"}}", admin)));

        Assert.Equal(jobId, duplicateDoc.RootElement.GetProperty("jobId").GetInt64());
        Assert.Equal("ArchivePending", duplicateDoc.RootElement.GetProperty("status").GetString());
    }

    [Fact]
    public async Task AgentLease_RejectsStaleCallbacks_AndExpiredRunningJobCanBeReclaimed()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = factory.CreateClient();
        var agentToken = ("X-Agent-Token", "demo-agent-token");
        var (archiveId, jobId) = await CreateQuarterlyArchiveJobAsync(client);

        using var firstClaim = await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/archive/agent/jobs/claim",
            "{\"agentId\":\"TEST-A\",\"leaseSeconds\":300,\"max\":1}", agentToken)));
        Assert.Equal(jobId, firstClaim.RootElement.GetProperty("jobId").GetInt64());
        var firstVersion = firstClaim.RootElement.GetProperty("claimVersion").GetInt32();

        var wrongAgent = await client.SendAsync(Req(HttpMethod.Post, $"/api/archive/agent/jobs/{jobId}/progress",
            $"{{\"agentId\":\"TEST-B\",\"claimVersion\":{firstVersion},\"bytesProcessed\":1,\"note\":\"wrong owner\"}}", agentToken));
        Assert.Equal(System.Net.HttpStatusCode.NotFound, wrongAgent.StatusCode);

        var wrongVersion = await client.SendAsync(Req(HttpMethod.Post, $"/api/archive/agent/jobs/{jobId}/complete",
            $"{{\"agentId\":\"TEST-A\",\"claimVersion\":{firstVersion + 1},\"sha256\":\"deadbeef\",\"storagePath\":\"x\",\"manifestPath\":\"y\"}}", agentToken));
        Assert.Equal(System.Net.HttpStatusCode.NotFound, wrongVersion.StatusCode);

        await ExpireLeaseAsync(factory, jobId);

        using var secondClaim = await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/archive/agent/jobs/claim",
            "{\"agentId\":\"TEST-B\",\"leaseSeconds\":300,\"max\":1}", agentToken)));
        Assert.Equal(jobId, secondClaim.RootElement.GetProperty("jobId").GetInt64());
        var secondVersion = secondClaim.RootElement.GetProperty("claimVersion").GetInt32();
        Assert.True(secondVersion > firstVersion);

        var staleProgress = await client.SendAsync(Req(HttpMethod.Post, $"/api/archive/agent/jobs/{jobId}/progress",
            $"{{\"agentId\":\"TEST-A\",\"claimVersion\":{firstVersion},\"bytesProcessed\":2,\"note\":\"stale\"}}", agentToken));
        Assert.Equal(System.Net.HttpStatusCode.NotFound, staleProgress.StatusCode);

        (await client.SendAsync(Req(HttpMethod.Post, $"/api/archive/agent/jobs/{jobId}/progress",
            $"{{\"agentId\":\"TEST-B\",\"claimVersion\":{secondVersion},\"bytesProcessed\":4096,\"note\":\"current\"}}", agentToken))).EnsureSuccessStatusCode();

        using var jobDoc = await Json(await client.GetAsync($"/api/archive/jobs/{jobId}"));
        Assert.Equal(4096, jobDoc.RootElement.GetProperty("bytesProcessed").GetInt64());
        Assert.Equal("TEST-B", jobDoc.RootElement.GetProperty("leaseOwner").GetString());
        Assert.Equal(archiveId, jobDoc.RootElement.GetProperty("archiveId").GetString());
    }

    [Fact]
    public async Task CompleteDuplicateContent_PhysicallyReferencesCanonicalArchive()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = factory.CreateClient();
        var admin = ("X-User", "domain\\sp.admin");
        var agentToken = ("X-Agent-Token", "demo-agent-token");
        const string firstArchiveId = "ARC-DEMO-000001";
        const string secondArchiveId = "ARC-DEMO-000002";
        const string sha = "ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff";
        var bytes = Encoding.UTF8.GetBytes("shared duplicate payload");

        var firstJobId = await ApproveCreateAndClaimAsync(factory, client, firstArchiveId, "DEDUP-A", admin, agentToken, bytes, sha);
        var secondJobId = await ApproveCreateAndClaimAsync(factory, client, secondArchiveId, "DEDUP-B", admin, agentToken, bytes, sha);

        using var firstItem = await Json(await client.GetAsync($"/api/archive/items/{firstArchiveId}"));
        using var secondItem = await Json(await client.GetAsync($"/api/archive/items/{secondArchiveId}"));
        Assert.Equal("Archived", firstItem.RootElement.GetProperty("status").GetString());
        Assert.Equal("Archived", secondItem.RootElement.GetProperty("status").GetString());
        Assert.False(firstItem.RootElement.GetProperty("isDeduplicated").GetBoolean());
        Assert.True(secondItem.RootElement.GetProperty("isDeduplicated").GetBoolean());
        Assert.EndsWith(".ref", secondItem.RootElement.GetProperty("storagePath").GetString(), StringComparison.OrdinalIgnoreCase);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MonitoringDbContext>();
            var refRow = await db.ArchiveContentRefs.SingleAsync(r => r.Sha256 == sha);
            Assert.Equal(firstArchiveId, refRow.CanonicalArchiveId);
            Assert.Equal(2, refRow.RefCount);
            var storage = scope.ServiceProvider.GetRequiredService<IArchiveStorage>();
            using var read = await storage.OpenReadAsync(secondArchiveId);
            using var ms = new MemoryStream();
            await read.CopyToAsync(ms);
            Assert.Equal(bytes, ms.ToArray());
        }

        Assert.True(firstJobId > 0);
        Assert.True(secondJobId > 0);
    }

    private static async Task<(string ArchiveId, long JobId)> CreateQuarterlyArchiveJobAsync(HttpClient client)
    {
        var admin = ("X-User", "domain\\sp.admin");
        using var policiesDoc = await Json(await client.GetAsync("/api/archive/policies"));
        var policyId = policiesDoc.RootElement.GetProperty("items").EnumerateArray()
            .First(p => p.TryGetProperty("folderPath", out var f) && f.GetString() == "/sites/archive/Shared Documents")
            .GetProperty("id").GetInt64();

        using var scanDoc = await Json(await client.SendAsync(Req(HttpMethod.Post, $"/api/archive/policies/{policyId}/scan", null, admin)));
        Assert.True(scanDoc.RootElement.GetProperty("created").GetInt32() >= 1);

        using var candDoc = await Json(await client.GetAsync("/api/archive/candidates"));
        var archiveId = candDoc.RootElement.GetProperty("items").EnumerateArray()
            .First(x => x.GetProperty("fileName").GetString() == "quarterly-backup.zip")
            .GetProperty("archiveId").GetString()!;

        (await client.SendAsync(Req(HttpMethod.Post, $"/api/archive/items/{archiveId}/approve", null, admin))).EnsureSuccessStatusCode();
        using var jobDoc = await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/archive/jobs", $"{{\"archiveId\":\"{archiveId}\"}}", admin)));
        return (archiveId, jobDoc.RootElement.GetProperty("jobId").GetInt64());
    }

    private static async Task ExpireLeaseAsync(CustomWebApplicationFactory factory, long jobId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MonitoringDbContext>();
        var job = await db.ArchiveJobs.SingleAsync(j => j.Id == jobId);
        job.LeaseUntil = DateTime.UtcNow.AddMinutes(-10);
        await db.SaveChangesAsync();
    }

    private static async Task<long> ApproveCreateAndClaimAsync(
        CustomWebApplicationFactory factory,
        HttpClient client,
        string archiveId,
        string agentId,
        (string, string) admin,
        (string, string) agentToken,
        byte[] bytes,
        string sha)
    {
        (await client.SendAsync(Req(HttpMethod.Post, $"/api/archive/items/{archiveId}/approve", null, admin))).EnsureSuccessStatusCode();
        using var jobDoc = await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/archive/jobs", $"{{\"archiveId\":\"{archiveId}\"}}", admin)));
        var jobId = jobDoc.RootElement.GetProperty("jobId").GetInt64();
        await WriteArchiveContentAsync(factory, archiveId, bytes);

        using var claimDoc = await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/archive/agent/jobs/claim",
            $"{{\"agentId\":\"{agentId}\",\"leaseSeconds\":300,\"max\":1}}", agentToken)));
        Assert.Equal(jobId, claimDoc.RootElement.GetProperty("jobId").GetInt64());
        var claimVersion = claimDoc.RootElement.GetProperty("claimVersion").GetInt32();

        string storagePath;
        string manifestPath;
        using (var scope = factory.Services.CreateScope())
        {
            var storage = scope.ServiceProvider.GetRequiredService<IArchiveStorage>();
            storagePath = storage.GetStoragePath(archiveId).Replace("\\", "\\\\");
            manifestPath = storage.GetManifestPath(archiveId).Replace("\\", "\\\\");
        }

        (await client.SendAsync(Req(HttpMethod.Post, $"/api/archive/agent/jobs/{jobId}/complete",
            $"{{\"agentId\":\"{agentId}\",\"claimVersion\":{claimVersion},\"sha256\":\"{sha}\",\"storagePath\":\"{storagePath}\",\"manifestPath\":\"{manifestPath}\",\"shortcutUrl\":\"/sites/archive/Shared Documents/{archiveId}.url\"}}",
            agentToken))).EnsureSuccessStatusCode();
        return jobId;
    }

    private static async Task WriteArchiveContentAsync(CustomWebApplicationFactory factory, string archiveId, byte[] bytes)
    {
        using var scope = factory.Services.CreateScope();
        var storage = scope.ServiceProvider.GetRequiredService<IArchiveStorage>();
        await using (var staging = await storage.OpenStagingWriteAsync(archiveId))
        {
            await staging.WriteAsync(bytes);
        }

        Assert.True(await storage.CommitAsync(archiveId));
    }
}
