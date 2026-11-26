using System.Text.Json;

namespace Monitoring.Api.Tests;

/// <summary>
/// CenterClient / Archive Agent 协议契约测试（净文档 29.14）。
/// 该测试不引用 net472 的 Archive.Agent，而是用与 CenterClient 中相同的 JSON 形状验证：
/// API 返回的 claim 响应、心跳/完成/失败 payload，都能被 Agent 端正确反序列化。
/// 防止双方协议字段名/大小写/类型漂移。
/// </summary>
public class CenterClientContractTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;
    public CenterClientContractTests(CustomWebApplicationFactory factory) => _factory = factory;

    private static async Task<JsonDocument> Json(HttpResponseMessage r)
    {
        r.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await r.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task ClaimResponse_HasFieldsAgentExpects()
    {
        var client = _factory.CreateClient();

        // 准备一个待领取的归档任务
        using var policies = await Json(await client.GetAsync("/api/archive/policies"));
        var policyId = policies.RootElement.GetProperty("items").EnumerateArray()
            .First(p => p.GetProperty("name").GetString() == "演示可执行归档策略").GetProperty("id").GetInt64();

        var admin = new HttpRequestMessage(HttpMethod.Post, $"/api/archive/policies/{policyId}/scan");
        admin.Headers.Add("X-User", "domain\\sp.admin");
        (await client.SendAsync(admin)).EnsureSuccessStatusCode();

        using var cands = await Json(await client.GetAsync("/api/archive/candidates"));
        var archiveId = cands.RootElement.GetProperty("items").EnumerateArray()
            .First(x => x.GetProperty("fileName").GetString() == "quarterly-backup.zip")
            .GetProperty("archiveId").GetString()!;

        var approve = new HttpRequestMessage(HttpMethod.Post, $"/api/archive/items/{archiveId}/approve");
        approve.Headers.Add("X-User", "domain\\sp.admin");
        (await client.SendAsync(approve)).EnsureSuccessStatusCode();

        var createJob = new HttpRequestMessage(HttpMethod.Post, "/api/archive/jobs") { Content = new StringContent($"{{\"archiveId\":\"{archiveId}\"}}", System.Text.Encoding.UTF8, "application/json") };
        createJob.Headers.Add("X-User", "domain\\sp.admin");
        (await client.SendAsync(createJob)).EnsureSuccessStatusCode();

        // 模拟 Agent 调用 claim
        var claim = new HttpRequestMessage(HttpMethod.Post, "/api/archive/agent/jobs/claim")
        {
            Content = new StringContent("{\"agentId\":\"TEST-AGENT\",\"leaseSeconds\":300,\"max\":1}", System.Text.Encoding.UTF8, "application/json")
        };
        claim.Headers.Add("X-Agent-Token", "demo-agent-token");
        using var resp = await client.SendAsync(claim);
        Assert.Equal(System.Net.HttpStatusCode.OK, resp.StatusCode);

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        var root = doc.RootElement;

        // 核心字段：Agent 端 ClaimedJob 解析依赖这些键
        Assert.True(root.TryGetProperty("jobId", out var jobIdProp) && jobIdProp.GetInt64() > 0);
        Assert.True(root.TryGetProperty("claimVersion", out var claimVersionProp) && claimVersionProp.GetInt32() > 0);
        Assert.True(root.TryGetProperty("jobType", out var jt) && jt.GetString() == "Archive");
        Assert.True(root.TryGetProperty("archiveId", out var aid) && aid.GetString() == archiveId);
        Assert.True(root.TryGetProperty("item", out var item) && item.ValueKind == JsonValueKind.Object);
        Assert.True(item.TryGetProperty("siteUrl", out _));
        Assert.True(item.TryGetProperty("originalUrl", out _));
        Assert.True(item.TryGetProperty("fileName", out _));
        Assert.True(item.TryGetProperty("fileLength", out var len) && len.GetInt64() > 0);

        // 模拟 Agent 上报完成
        var jobId = jobIdProp.GetInt64();
        var claimVersion = claimVersionProp.GetInt32();
        var done = new HttpRequestMessage(HttpMethod.Post, $"/api/archive/agent/jobs/{jobId}/complete")
        {
            Content = new StringContent($"{{\"agentId\":\"TEST-AGENT\",\"claimVersion\":{claimVersion},\"sha256\":\"deadbeef\",\"storagePath\":\"\\\\\\\\nas\\\\x.bin\",\"manifestPath\":\"\\\\\\\\nas\\\\x.json\",\"shortcutUrl\":\"/sites/archive/Shared Documents/_archived.url\"}}", System.Text.Encoding.UTF8, "application/json")
        };
        done.Headers.Add("X-Agent-Token", "demo-agent-token");
        (await client.SendAsync(done)).EnsureSuccessStatusCode();

        // 验证状态机推进
        using var item2 = await Json(await client.GetAsync($"/api/archive/items/{archiveId}"));
        Assert.Equal("Archived", item2.RootElement.GetProperty("status").GetString());
        Assert.Equal("deadbeef", item2.RootElement.GetProperty("sha256").GetString());
    }

    [Fact]
    public async Task Claim_WithoutToken_Unauthorized()
    {
        var client = _factory.CreateClient();
        var claim = new HttpRequestMessage(HttpMethod.Post, "/api/archive/agent/jobs/claim")
        {
            Content = new StringContent("{\"agentId\":\"X\"}", System.Text.Encoding.UTF8, "application/json")
        };
        using var resp = await client.SendAsync(claim);
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, resp.StatusCode);
    }
}
