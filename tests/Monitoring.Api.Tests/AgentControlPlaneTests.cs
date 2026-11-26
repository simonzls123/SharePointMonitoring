using System.Net;
using System.Text;
using System.Text.Json;

namespace Monitoring.Api.Tests;

/// <summary>
/// P1 修复回归测试（总 PRD v2 重新评估后补）：
/// - AC-08：心跳 identityBlockReason 落库（Agent 身份冲突可被中心/Web 看见）。
/// - AC-04：LocalControlOnly 时 Web PUT 返回 409 localPolicyBlocked；batch 接口不绕过 LocalLocked。
/// </summary>
public class AgentControlPlaneTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;
    public AgentControlPlaneTests(CustomWebApplicationFactory factory) => _factory = factory;

    private static HttpRequestMessage Req(HttpMethod m, string url, string? body = null, params (string, string)[] headers)
    {
        var r = new HttpRequestMessage(m, url);
        if (body != null) r.Content = new StringContent(body, Encoding.UTF8, "application/json");
        foreach (var (k, v) in headers) r.Headers.Add(k, v);
        return r;
    }

    private static async Task<JsonDocument> Json(HttpResponseMessage r)
        => JsonDocument.Parse(await r.Content.ReadAsStringAsync());

    [Fact]
    public async Task Heartbeat_IdentityConflict_IsPersisted_AndVisibleInNodeList()
    {
        var client = _factory.CreateClient();

        // 正常心跳获取 serverId（demo-agent-token → WFE01）。
        var hb = await client.SendAsync(Req(HttpMethod.Post, "/api/agents/heartbeat",
            "{\"agentId\":\"WFE01\",\"serverName\":\"WFE01\",\"status\":\"Healthy\"}",
            ("X-Agent-Token", "demo-agent-token")));
        hb.EnsureSuccessStatusCode();
        using var hbDoc = await Json(hb);
        var serverId = hbDoc.RootElement.GetProperty("serverId").GetInt64();

        // 带身份冲突状态的心跳 → identity_block_reason 落库（AC-08）。
        var conflictHb = await client.SendAsync(Req(HttpMethod.Post, "/api/agents/heartbeat",
            "{\"agentId\":\"WFE01\",\"serverName\":\"WFE01\",\"status\":\"Healthy\","
            + "\"serviceState\":\"ServiceBlocked/IdentityConflict\","
            + "\"identityBlockReason\":\"中心 ServerId 漂移（测试）\"}",
            ("X-Agent-Token", "demo-agent-token")));
        conflictHb.EnsureSuccessStatusCode();

        using var agentsDoc = await Json(await client.GetAsync("/api/agents"));
        var node = agentsDoc.RootElement.GetProperty("items").EnumerateArray()
            .Single(x => x.GetProperty("id").GetInt64() == serverId);
        Assert.Equal("中心 ServerId 漂移（测试）", node.GetProperty("identityBlockReason").GetString());
    }

    [Fact]
    public async Task SetModule_WhenLocalControlOnly_Returns409LocalPolicyBlocked()
    {
        var client = _factory.CreateClient();
        var serverId = await HeartbeatServerIdAsync(client);

        // 心跳上报某模块 configSource=LocalControlOnly（本地关闭远程通道）。
        var hb = await client.SendAsync(Req(HttpMethod.Post, "/api/agents/heartbeat",
            "{\"agentId\":\"WFE01\",\"serverName\":\"WFE01\",\"status\":\"Healthy\",\"modules\":["
            + "{\"moduleKey\":\"IisTraffic\",\"localEnabled\":true,\"allowRemoteOverride\":true,"
            + "\"remoteOverrideMode\":\"Inherit\",\"effectiveEnabled\":true,\"configSource\":\"LocalControlOnly\","
            + "\"remoteControlState\":\"RemoteDisabled\",\"runtimeState\":\"Running\"}]}",
            ("X-Agent-Token", "demo-agent-token")));
        hb.EnsureSuccessStatusCode();

        var put = await client.SendAsync(Req(HttpMethod.Put, $"/api/server-nodes/{serverId}/agent-modules/IisTraffic",
            "{\"remoteOverrideMode\":\"Enabled\",\"reason\":\"test\"}",
            ("X-User", "admin"), ("X-Role", "SystemAdmin")));

        Assert.Equal(HttpStatusCode.Conflict, put.StatusCode);
        using var doc = await Json(put);
        Assert.True(doc.RootElement.GetProperty("localPolicyBlocked").GetBoolean());
    }

    [Fact]
    public async Task BatchSetModules_DoesNotBypassLocalLocked()
    {
        var client = _factory.CreateClient();
        var serverId = await HeartbeatServerIdAsync(client);

        // 心跳上报 allowRemoteOverride=false（LocalLocked）。
        var hb = await client.SendAsync(Req(HttpMethod.Post, "/api/agents/heartbeat",
            "{\"agentId\":\"WFE01\",\"serverName\":\"WFE01\",\"status\":\"Healthy\",\"modules\":["
            + "{\"moduleKey\":\"UlsErrors\",\"localEnabled\":true,\"allowRemoteOverride\":false,"
            + "\"remoteOverrideMode\":\"Inherit\",\"effectiveEnabled\":true,\"configSource\":\"LocalLocked\","
            + "\"remoteControlState\":\"BlockedByLocalPolicy\",\"runtimeState\":\"Running\"}]}",
            ("X-Agent-Token", "demo-agent-token")));
        hb.EnsureSuccessStatusCode();

        var batchBodySent = $"{{\"items\":[{{\"serverNodeId\":{serverId},\"moduleKey\":\"UlsErrors\","
            + "\"request\":{\"remoteOverrideMode\":\"Disabled\",\"reason\":\"test\"}}]}";
        var batch = await client.SendAsync(Req(HttpMethod.Put, "/api/server-nodes/agent-modules/batch",
            batchBodySent,
            ("X-User", "admin"), ("X-Role", "SystemAdmin")));
        var batchBody = await batch.Content.ReadAsStringAsync();
        Assert.True(batch.IsSuccessStatusCode, $"batch PUT failed: {(int)batch.StatusCode} {batchBody}");

        using var doc = await Json(batch);
        var first = doc.RootElement.GetProperty("results")[0];
        Assert.False(first.GetProperty("ok").GetBoolean());
        Assert.Contains("LocalLocked", first.GetProperty("message").GetString());
    }

    private async Task<long> HeartbeatServerIdAsync(HttpClient client)
    {
        var hb = await client.SendAsync(Req(HttpMethod.Post, "/api/agents/heartbeat",
            "{\"agentId\":\"WFE01\",\"serverName\":\"WFE01\",\"status\":\"Healthy\"}",
            ("X-Agent-Token", "demo-agent-token")));
        hb.EnsureSuccessStatusCode();
        using var doc = await Json(hb);
        return doc.RootElement.GetProperty("serverId").GetInt64();
    }
}
