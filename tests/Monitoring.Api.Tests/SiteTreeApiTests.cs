using System.Text;
using System.Text.Json;

namespace Monitoring.Api.Tests;

/// <summary>
/// 管理中心"选择归档目录"：Agent 上报网站集目录树 → 中心组装成嵌套树给页面。
/// 现场口径（2026-09-19）：页面要能打开**所有网站集**的树结构后选目录，不能要求"先扫描才有目录"。
/// </summary>
public class SiteTreeApiTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;
    public SiteTreeApiTests(CustomWebApplicationFactory factory) => _factory = factory;

    private static HttpRequestMessage Req(HttpMethod m, string url, object? body = null, bool agent = false)
    {
        var r = new HttpRequestMessage(m, url);
        if (body != null)
            r.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        if (agent) r.Headers.Add("X-Agent-Token", "demo-agent-token");
        r.Headers.Add("X-User", "domain\\sp.admin");
        r.Headers.Add("X-Role", "SystemAdmin");
        return r;
    }

    [Fact]
    public async Task AgentPush_Then_TreeIsNestedAndReplacedOnRepush()
    {
        var client = _factory.CreateClient();
        var site = "https://tree-" + Guid.NewGuid().ToString("N").Substring(0, 6) + ".contoso.local";

        var push = new
        {
            agentId = "TREE-AGENT",
            siteUrl = site,
            sitePath = "/sites/A",
            folders = new object[]
            {
                new { path = "/sites/A/Shared Documents", name = "Shared Documents", fileCount = 3 },
                new { path = "/sites/A/Shared Documents/子目录", name = "子目录", fileCount = 1 },
                new { path = "/sites/A/DocLib", name = "DocLib", fileCount = 0 }
            }
        };
        (await client.SendAsync(Req(HttpMethod.Post, "/api/archive/agent/tree", push, agent: true))).EnsureSuccessStatusCode();

        using var doc = JsonDocument.Parse(await client.GetStringAsync("/api/archive/sites/tree"));
        var node = doc.RootElement.GetProperty("sites").EnumerateArray().First(s => s.GetProperty("siteUrl").GetString() == site);
        var roots = node.GetProperty("folders").EnumerateArray().ToList();
        Assert.Equal(2, roots.Count);                                        // Shared Documents / DocLib
        var shared = roots.First(f => f.GetProperty("name").GetString() == "Shared Documents");
        var child = shared.GetProperty("children").EnumerateArray().Single();
        Assert.Equal("子目录", child.GetProperty("name").GetString());        // 子目录挂在父目录下

        // 整片覆盖：重报只留一个目录，旧的应当消失（目录被删掉后页面不再显示）
        var repush = new
        {
            agentId = "TREE-AGENT",
            siteUrl = site,
            sitePath = "/sites/A",
            folders = new object[] { new { path = "/sites/A/DocLib", name = "DocLib", fileCount = 0 } }
        };
        (await client.SendAsync(Req(HttpMethod.Post, "/api/archive/agent/tree", repush, agent: true))).EnsureSuccessStatusCode();
        using var doc2 = JsonDocument.Parse(await client.GetStringAsync("/api/archive/sites/tree"));
        var node2 = doc2.RootElement.GetProperty("sites").EnumerateArray().First(s => s.GetProperty("siteUrl").GetString() == site);
        var roots2 = node2.GetProperty("folders").EnumerateArray().ToList();
        Assert.Single(roots2);
        Assert.Equal("DocLib", roots2[0].GetProperty("name").GetString());
    }
}
