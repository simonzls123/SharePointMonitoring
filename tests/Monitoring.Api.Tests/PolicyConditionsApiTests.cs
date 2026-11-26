using System.Text;
using System.Text.Json;

namespace Monitoring.Api.Tests;

/// <summary>
/// 回归：策略"条件全集"必须经 REST 真正落库。
///
/// 现场缺陷（2026-09-19 大站点真机测试复现）：<c>PolicyRequest</c> 只声明了 MinFileSizeMb 等少数字段，
/// 而前端策略表单会提交 MaxFileSizeMb / CreatedDays / LastAccessDays / AccessWindowDays /
/// MaxAccessCountInWindow / NeverAccessedOnly / ScopeListUrl / ScheduleWindow / PlaceholderMode /
/// OnlineOpenEnabled；JSON 绑定静默丢弃未知属性 → PUT maxFileSizeMb=12 后
/// <c>archive_policy.max_file_size_mb</c> 仍是 NULL，14 万文件站点按 5–12MB 扫描把 50MB 文件也算了进去，
/// "1 年未访问"策略同样永远没有访问条件（保存即丢）。
/// </summary>
public class PolicyConditionsApiTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;
    public PolicyConditionsApiTests(CustomWebApplicationFactory factory) => _factory = factory;

    private static HttpRequestMessage Req(HttpMethod m, string url, object body)
    {
        var r = new HttpRequestMessage(m, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
        };
        r.Headers.Add("X-User", "domain\\sp.admin");
        r.Headers.Add("X-Role", "SystemAdmin");   // 写策略需要 SystemAdmin（否则 403 → 响应无 id）
        return r;
    }

    private static object Payload(string name, object? overrides = null)
    {
        var baseObj = new Dictionary<string, object?>
        {
            ["name"] = name,
            ["scopeSiteUrl"] = "https://conditions.contoso.local",
            ["folderPath"] = "/sites/conditions/Shared Documents/cold",
            ["scopeListUrl"] = "/sites/conditions/Shared Documents",
            ["lastModifiedDays"] = 180,
            ["createdDays"] = 365,
            ["minFileSizeMb"] = 5,
            ["maxFileSizeMb"] = 12,
            ["lastAccessDays"] = 365,
            ["accessWindowDays"] = 365,
            ["maxAccessCountInWindow"] = 0,
            ["neverAccessedOnly"] = true,
            ["includeExtensions"] = ".bin",
            ["excludePaths"] = "/sites/conditions/Shared Documents/Keep",
            ["scheduleWindow"] = "22:00-06:00",
            ["placeholderMode"] = "ReadOnlyProxy",
            ["onlineOpenEnabled"] = true,
            ["requireApproval"] = true,
            ["retentionDays"] = 365,
            ["dispositionAction"] = "None",
            ["autoArchive"] = false,
            ["enabled"] = true,
        };
        if (overrides is Dictionary<string, object?> ov)
            foreach (var kv in ov) baseObj[kv.Key] = kv.Value;
        return baseObj;
    }

    private static async Task<JsonElement> FindPolicyAsync(HttpClient client, string name)
    {
        using var doc = JsonDocument.Parse(await client.GetStringAsync("/api/archive/policies"));
        return doc.RootElement.GetProperty("items").EnumerateArray()
            .First(p => p.GetProperty("name").GetString() == name).Clone();
    }

    [Fact]
    public async Task Create_Then_Update_PersistsAllConditions()
    {
        var client = _factory.CreateClient();
        var name = "条件全集-" + Guid.NewGuid().ToString("N").Substring(0, 6);

        // 1) 新建：条件必须全部落库（而不是被 JSON 绑定丢掉）
        using (var created = JsonDocument.Parse(await (await client.SendAsync(
            Req(HttpMethod.Post, "/api/archive/policies", Payload(name)))).Content.ReadAsStringAsync()))
        {
            var id = created.RootElement.GetProperty("id").GetInt64();
            var row = await FindPolicyAsync(client, name);
            Assert.Equal(12, row.GetProperty("maxFileSizeMb").GetInt32());
            Assert.Equal(365, row.GetProperty("createdDays").GetInt32());
            Assert.Equal(365, row.GetProperty("lastAccessDays").GetInt32());
            Assert.Equal(365, row.GetProperty("accessWindowDays").GetInt32());
            Assert.Equal(0, row.GetProperty("maxAccessCountInWindow").GetInt32());
            Assert.True(row.GetProperty("neverAccessedOnly").GetBoolean());
            Assert.Equal("/sites/conditions/Shared Documents", row.GetProperty("scopeListUrl").GetString());
            Assert.Equal("22:00-06:00", row.GetProperty("scheduleWindow").GetString());
            Assert.Equal("ReadOnlyProxy", row.GetProperty("placeholderMode").GetString());
            Assert.True(row.GetProperty("onlineOpenEnabled").GetBoolean());

            // 2) 编辑：改一个条件、清一个条件，语义与既有字段一致（显式传值即覆盖、null 即清空）
            var updated = Payload(name, new Dictionary<string, object?>
            {
                ["maxFileSizeMb"] = 40,     // 改
                ["lastAccessDays"] = null,  // 清
            });
            (await client.SendAsync(Req(HttpMethod.Put, $"/api/archive/policies/{id}", updated))).EnsureSuccessStatusCode();
            var row2 = await FindPolicyAsync(client, name);
            Assert.Equal(40, row2.GetProperty("maxFileSizeMb").GetInt32());
            Assert.Equal(JsonValueKind.Null, row2.GetProperty("lastAccessDays").ValueKind);
            Assert.True(row2.GetProperty("neverAccessedOnly").GetBoolean());   // 未传的开关保持原值
        }
    }
}
