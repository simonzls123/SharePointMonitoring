using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Monitoring.Infrastructure;
using Monitoring.Infrastructure.Entities;

namespace Monitoring.Api.Tests;

public class ApiIntegrationTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;
    public ApiIntegrationTests(CustomWebApplicationFactory factory) => _factory = factory;

    private static HttpRequestMessage Req(HttpMethod m, string url, string? body = null, params (string, string)[] headers)
    {
        var r = new HttpRequestMessage(m, url);
        if (body != null) r.Content = new StringContent(body, Encoding.UTF8, "application/json");
        foreach (var (k, v) in headers) r.Headers.Add(k, v);
        return r;
    }

    private static async Task<JsonDocument> Json(HttpResponseMessage r)
        => JsonDocument.Parse(await r.Content.ReadAsStringAsync());

    /// <summary>
    /// 断言成功状态码；失败时把**响应体**一起带进断言消息。
    /// 现场（2026-09-23）：原来只用 EnsureSuccessStatusCode，遇到 500 看不到服务端异常，
    /// 只能另写脚本复现；开发环境里响应体本身就是异常堆栈。
    /// </summary>
    private static async Task<string> OkBodyAsync(HttpResponseMessage r, string what)
    {
        var body = await r.Content.ReadAsStringAsync();
        Assert.True(r.IsSuccessStatusCode, $"{what} -> {(int)r.StatusCode} {r.StatusCode}\n{body}");
        return body;
    }

    [Fact]
    public async Task Overview_ReturnsAlertsAndTopRiskSites()
    {
        var client = _factory.CreateClient();
        var resp = await client.GetAsync("/api/dashboard/overview");
        resp.EnsureSuccessStatusCode();
        using var doc = await Json(resp);
        var root = doc.RootElement;

        Assert.True(root.GetProperty("redAlertCount").GetInt32() >= 1);
        var topSites = root.GetProperty("topRiskSites");
        Assert.Contains(topSites.EnumerateArray(), s => s.GetProperty("url").GetString()!.Contains("finance"));
    }

    [Fact]
    public async Task Sites_FinanceRecommendsHighPrioritySplit()
    {
        var client = _factory.CreateClient();
        using var doc = await Json(await client.GetAsync("/api/dashboard/sites"));
        var items = doc.RootElement.GetProperty("items");
        var finance = items.EnumerateArray().First(x => x.GetProperty("url").GetString()!.Contains("finance"));
        Assert.Equal("高优先级拆分", finance.GetProperty("recommendation").GetString());
    }

    [Fact]
    public async Task IisAnalysis_RequestScope_SeparatesBusinessAndUnassignedTraffic()
    {
        var marker = "SCOPE-" + Guid.NewGuid().ToString("N");
        var now = DateTime.UtcNow;
        var bucket = new DateTime(now.Ticks - now.Ticks % TimeSpan.TicksPerMinute, DateTimeKind.Utc)
            .AddMinutes(-(now.Minute % 5));
        long siteId;

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MonitoringDbContext>();
            siteId = await db.SiteCollections.Select(x => x.Id).FirstAsync();
            db.Request5minSummaries.AddRange(
                new Request5minSummary
                {
                    BucketStart = bucket, ServerId = 1, SiteCollectionId = siteId,
                    RequestType = marker, RequestCount = 10, Error5xxCount = 1,
                    P95Ms = 90001, P99Ms = 90002
                },
                new Request5minSummary
                {
                    BucketStart = bucket, ServerId = 1, SiteCollectionId = null,
                    RequestType = marker, RequestCount = 20, Error5xxCount = 2,
                    P95Ms = 90003, P99Ms = 90004
                });
            db.IisRequestRaws.AddRange(
                new IisRequestRaw
                {
                    ServerId = 1, RequestTime = now, UriStem = "/scope/business",
                    StatusCode = 500, TimeTakenMs = 90005, RequestType = marker,
                    SiteCollectionId = siteId, LineKey = marker + "-business"
                },
                new IisRequestRaw
                {
                    ServerId = 1, RequestTime = now, UriStem = "/scope/unassigned",
                    StatusCode = 500, TimeTakenMs = 90006, RequestType = marker,
                    SiteCollectionId = null, LineKey = marker + "-unassigned"
                });
            await db.SaveChangesAsync();
        }

        var client = _factory.CreateClient();
        using var businessTop = await Json(await client.GetAsync(
            $"/api/iis/top-urls?top=200&withinMinutes=60&requestScope=business"));
        using var unassignedTop = await Json(await client.GetAsync(
            $"/api/iis/top-urls?top=200&withinMinutes=60&requestScope=unassigned"));
        using var allTop = await Json(await client.GetAsync(
            $"/api/iis/top-urls?top=200&withinMinutes=60&requestScope=all"));

        var businessItems = businessTop.RootElement.GetProperty("items").EnumerateArray()
            .Where(x => x.GetProperty("requestType").GetString() == marker).ToList();
        var unassignedItems = unassignedTop.RootElement.GetProperty("items").EnumerateArray()
            .Where(x => x.GetProperty("requestType").GetString() == marker).ToList();
        var allItems = allTop.RootElement.GetProperty("items").EnumerateArray()
            .Where(x => x.GetProperty("requestType").GetString() == marker).ToList();

        Assert.Single(businessItems);
        Assert.Equal(siteId, businessItems[0].GetProperty("siteCollectionId").GetInt64());
        Assert.Single(unassignedItems);
        Assert.Equal(JsonValueKind.Null, unassignedItems[0].GetProperty("siteCollectionId").ValueKind);
        Assert.Equal(2, allItems.Count);

        using var businessSlow = await Json(await client.GetAsync(
            $"/api/iis/slow-requests?minMs=90000&page=1&pageSize=20&withinMinutes=60&requestScope=business"));
        using var unassignedSlow = await Json(await client.GetAsync(
            $"/api/iis/slow-requests?minMs=90000&page=1&pageSize=20&withinMinutes=60&requestScope=unassigned"));
        Assert.Single(businessSlow.RootElement.GetProperty("items").EnumerateArray()
            .Where(x => x.GetProperty("requestType").GetString() == marker));
        Assert.Single(unassignedSlow.RootElement.GetProperty("items").EnumerateArray()
            .Where(x => x.GetProperty("requestType").GetString() == marker));

        using var trend = await Json(await client.GetAsync(
            "/api/iis/traffic-trend?withinMinutes=60&requestScope=all"));
        Assert.Equal(5, trend.RootElement.GetProperty("bucketMinutes").GetInt32());
        Assert.Contains(trend.RootElement.GetProperty("items").EnumerateArray(),
            x => x.GetProperty("bucketStart").GetDateTime() == bucket);
        Assert.True(trend.RootElement.GetProperty("summary").GetProperty("totalRequests").GetInt64() >= 30);
    }

    [Fact]
    public async Task Health_Full_ReportsLatestSchema_AndArchivePlaceholderAsFailure()
    {
        using var factory = _factory.WithWebHostBuilder(builder =>
            builder.UseSetting("Archive:StorageRoot", "<ARCHIVE_STORAGE_ROOT>"));
        var client = factory.CreateClient();
        var response = await client.GetAsync("/api/health/full");
        using var doc = JsonDocument.Parse(await OkBodyAsync(response, "GET /api/health/full"));

        Assert.Equal("69_shared_agent_sql_login.sql", doc.RootElement.GetProperty("schema").GetString());
        var archive = doc.RootElement.GetProperty("components").EnumerateArray()
            .Single(x => x.GetProperty("name").GetString() == "archive_storage");
        Assert.Equal("FAIL", archive.GetProperty("status").GetString());
        Assert.Contains("部署占位符", archive.GetProperty("detail").GetString());
    }

    [Fact]
    public async Task SiteDecision_ReturnsScoreBreakdownAndReasons()
    {
        var client = _factory.CreateClient();
        using var sitesDoc = await Json(await client.GetAsync("/api/dashboard/sites"));
        var finance = sitesDoc.RootElement.GetProperty("items").EnumerateArray().First(x => x.GetProperty("url").GetString()!.Contains("finance"));
        var id = finance.GetProperty("id").GetInt64();

        using var doc = await Json(await client.GetAsync($"/api/sites/{id}/decision"));
        Assert.True(doc.RootElement.GetProperty("score").GetProperty("totalScore").GetDecimal() > 85);
        Assert.True(doc.RootElement.GetProperty("reasons").GetArrayLength() >= 1);
    }

    /// <summary>
    /// 现场缺陷（2026-09-23）：/api/dashboard/sites 原来用**全局最新快照日**去 join 快照，
    /// 于是"今天只写进去一部分站点的快照"时（快照任务按站点依次写入），其余站点的
    /// 容量/增长全部变成 0 —— 生产体检项「站点容量快照」由 1/5 变成 0/5，看着像整片站点丢容量。
    /// 正确口径是**每个站点集各自的最新快照**。
    /// </summary>
    [Fact]
    public async Task Sites_CapacityUsesPerSiteLatestSnapshot_NotGlobalLatestDate()
    {
        var client = _factory.CreateClient();
        using var before = await Json(await client.GetAsync("/api/dashboard/sites?page=1&pageSize=100"));
        var items = before.RootElement.GetProperty("items").EnumerateArray().ToList();
        var withCapacity = items.Where(x => x.GetProperty("storageGb").GetDouble() > 0).ToList();
        Assert.NotEmpty(withCapacity);
        var victimId = withCapacity[0].GetProperty("id").GetInt64();
        var victimStorage = withCapacity[0].GetProperty("storageGb").GetDouble();
        var otherId = items.Select(x => x.GetProperty("id").GetInt64()).First(id => id != victimId);

        // 造出"另一个站点比所有人多一天快照"的情形（模拟快照任务只写完了一部分站点）
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MonitoringDbContext>();
            var maxDate = await db.SiteDailySnapshots.MaxAsync(x => (DateTime?)x.SnapshotDate) ?? DateTime.UtcNow.Date;
            db.SiteDailySnapshots.Add(new SiteDailySnapshot
            {
                SiteCollectionId = otherId,
                SnapshotDate = maxDate.AddDays(1),
                StorageBytes = 123L * 1024 * 1024
            });
            await db.SaveChangesAsync();
        }

        using var after = await Json(await client.GetAsync("/api/dashboard/sites?page=1&pageSize=100"));
        var victim = after.RootElement.GetProperty("items").EnumerateArray()
            .First(x => x.GetProperty("id").GetInt64() == victimId);
        Assert.Equal(victimStorage, victim.GetProperty("storageGb").GetDouble());
    }

    [Fact]
    public async Task Alerts_AckChangesStatus()
    {
        var client = _factory.CreateClient();
        using var listDoc = await Json(await client.GetAsync("/api/alerts"));
        var first = listDoc.RootElement.GetProperty("items").EnumerateArray().First();
        var id = first.GetProperty("id").GetInt64();

        // 2026-09-22 安全加固后：预警确认/关闭要求 X-Role ∈ {SystemAdmin, Operator, DBA, SPAdmin}
        // （此前只读的 Viewer 也能确认/关闭，会污染 MTTA/MTTR）。这里补上 Operator 角色，
        // 否则用例会拿到 403 —— 那是**预期行为**，不是缺陷。
        var ack = await client.SendAsync(Req(HttpMethod.Post, $"/api/alerts/{id}/ack", "{\"comment\":\"已通知 DBA\"}", ("X-User", "domain\\op"), ("X-Role", "Operator")));
        ack.EnsureSuccessStatusCode();

        using var after = await Json(await client.GetAsync("/api/alerts?status=Acknowledged"));
        Assert.Contains(after.RootElement.GetProperty("items").EnumerateArray(), x => x.GetProperty("id").GetInt64() == id);
    }

    [Fact]
    public async Task Rules_AreSeeded_And_UpdateRequiresAdmin()
    {
        var client = _factory.CreateClient();
        using var rulesDoc = await Json(await client.GetAsync("/api/rules"));
        Assert.True(rulesDoc.RootElement.GetProperty("total").GetInt32() >= 18);
        var ruleId = rulesDoc.RootElement.GetProperty("items").EnumerateArray().First().GetProperty("id").GetInt64();

        // 非管理员被拒
        var forbidden = await client.SendAsync(Req(HttpMethod.Put, $"/api/rules/{ruleId}", "{\"enabled\":true}", ("X-User", "viewer")));
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);

        // 管理员可改
        var ok = await client.SendAsync(Req(HttpMethod.Put, $"/api/rules/{ruleId}", "{\"yellowThreshold\":1234}", ("X-User", "admin"), ("X-Role", "SystemAdmin")));
        await OkBodyAsync(ok, "POST /api/ingest/batch");
    }

    [Fact]
    public async Task Ingest_RequiresToken_ThenAccepts()
    {
        var client = _factory.CreateClient();
        var batchId = "B-" + Guid.NewGuid().ToString("N");
        var lineKey = "L-" + Guid.NewGuid().ToString("N");
        var body = $"{{\"batchId\":\"{batchId}\",\"agentId\":\"WFE01\",\"items\":[{{\"type\":\"iis_request\",\"payload\":{{\"serverId\":1,\"requestTime\":\"2026-05-31T10:00:00Z\",\"uriStem\":\"/sites/finance/x.aspx\",\"statusCode\":200,\"timeTakenMs\":120,\"bytesSent\":100,\"lineKey\":\"{lineKey}\"}}}}]}}";

        // 无 Token 拒绝
        var noToken = await client.SendAsync(Req(HttpMethod.Post, "/api/ingest/batch", body));
        Assert.Equal(HttpStatusCode.Unauthorized, noToken.StatusCode);

        // 有 Token 接受
        var ok = await client.SendAsync(Req(HttpMethod.Post, "/api/ingest/batch", body, ("X-Agent-Token", "demo-agent-token")));
        ok.EnsureSuccessStatusCode();
        using var doc = await Json(ok);
        Assert.Equal(1, doc.RootElement.GetProperty("accepted").GetInt32());

        // 幂等：重复 batchId
        var dup = await client.SendAsync(Req(HttpMethod.Post, "/api/ingest/batch", body, ("X-Agent-Token", "demo-agent-token")));
        using var dupDoc = await Json(dup);
        Assert.True(dupDoc.RootElement.GetProperty("duplicate").GetBoolean());
    }

    [Fact]
    public async Task Ingest_BatchWithDetailRows_IsAccepted_AndDedupIsIdempotent()
    {
        // 现场缺陷（2026-09-23）：IngestService.DedupIisAsync / DedupUlsAsync / DedupEventLogAsync
        // 里用 `byKey.Keys.Chunk(1000)` 的分块**数组**直接做 EF 查询的 Contains →
        // .NET 10 解析成 ReadOnlySpan.Contains → TypeLoadException → 整个采集批次 500。
        // 之前没有任何用例真的通过 HTTP 采集入口送 IIS/ULS/事件明细，所以一直没被发现。
        var client = _factory.CreateClient();

        // 先心跳绑定（RequiresServerBinding 的批次要求 Token 已绑定 ServerNode 且 AgentId 一致）
        var hb = await client.SendAsync(Req(HttpMethod.Post, "/api/agents/heartbeat",
            "{\"agentId\":\"WFE01\",\"serverName\":\"WFE01\",\"serverRole\":\"WFE\",\"status\":\"Healthy\"}",
            ("X-Agent-Token", "demo-agent-token")));
        await OkBodyAsync(hb, "POST /api/agents/heartbeat（绑定）");

        var now = DateTime.UtcNow.ToString("O");
        var iis = "BATCH-IIS-" + Guid.NewGuid().ToString("N");
        var uls = "BATCH-ULS-" + Guid.NewGuid().ToString("N");
        var evt = "BATCH-EVT-" + Guid.NewGuid().ToString("N");
        var body = "{"
            + $"\"batchId\":\"{iis}\",\"agentId\":\"WFE01\",\"items\":["
            + "{\"type\":\"iis_request\",\"payload\":{"
            + $"\"serverId\":1,\"requestTime\":\"{now}\",\"uriStem\":\"/sites/a/x.aspx\",\"statusCode\":200,"
            + $"\"timeTakenMs\":12,\"bytesSent\":10,\"lineKey\":\"{iis}-L1\"}}}},"
            + "{\"type\":\"uls_log\",\"payload\":{"
            + $"\"serverId\":1,\"timestamp\":\"{now}\",\"message\":\"uls sample\",\"level\":\"Error\",\"lineKey\":\"{uls}-L1\"}}}},"
            + "{\"type\":\"event_log\",\"payload\":{"
            + $"\"serverId\":1,\"timeCreated\":\"{now}\",\"logName\":\"Application\",\"eventId\":1000,"
            + $"\"provider\":\"Test\",\"level\":2,\"machineName\":\"WFE01\",\"message\":\"evt sample\",\"lineKey\":\"{evt}-L1\"}}}}"
            + "]}";

        var resp = await client.SendAsync(Req(HttpMethod.Post, "/api/ingest/batch", body, ("X-Agent-Token", "demo-agent-token")));
        var respBody = await OkBodyAsync(resp, "POST /api/ingest/batch（IIS+ULS+事件明细）");
        using var doc = JsonDocument.Parse(respBody);
        Assert.Equal(3, doc.RootElement.GetProperty("accepted").GetInt32());

        // 重复同 batchId：幂等（不重复入库、不再抛异常）
        var dup = await client.SendAsync(Req(HttpMethod.Post, "/api/ingest/batch", body, ("X-Agent-Token", "demo-agent-token")));
        using var dupDoc = JsonDocument.Parse(await OkBodyAsync(dup, "POST /api/ingest/batch（重复批次）"));
        Assert.True(dupDoc.RootElement.GetProperty("duplicate").GetBoolean());

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MonitoringDbContext>();
        Assert.Equal(1, await db.IisRequestRaws.CountAsync(x => x.LineKey == iis + "-L1"));
        Assert.Equal(1, await db.UlsLogRaws.CountAsync(x => x.LineKey == uls + "-L1"));
        Assert.Equal(1, await db.EventLogRaws.CountAsync(x => x.LineKey == evt + "-L1"));
    }

    [Fact]
    public async Task Heartbeat_ModuleHealthDetail_IsPersisted_AndReadBackByModulesApi()
    {
        // 现场缺口（2026-09-23）：Agent/SqlCollector 一直在心跳里上报
        //   consecutiveFailures / lastSuccessUtc / nextAttemptUtc / lastErrorCode，
        // 但中心的 AgentModuleStatusDto 没有这些字段 → 模型绑定直接丢弃 →
        // agent_module_runtime_status 永远是 NULL，管理页"运行状态"下面的错误码永远不显示，
        // 运维只能看到开关、看不到"为什么坏"。这里守住"上报→落库→接口读回"整条链。
        var client = _factory.CreateClient();
        var failedAt = DateTime.UtcNow.AddMinutes(-3);
        var nextTry = DateTime.UtcNow.AddMinutes(5);
        var heartbeat = "{"
            + "\"agentId\":\"WFE01\",\"serverName\":\"WFE01\",\"serverRole\":\"WFE\",\"status\":\"Degraded\","
            + "\"modules\":[{\"moduleKey\":\"IisTraffic\",\"localEnabled\":true,\"allowRemoteOverride\":true,"
            + "\"remoteOverrideMode\":\"Inherit\",\"effectiveEnabled\":true,\"configSource\":\"Local\","
            + "\"remoteControlState\":\"Available\",\"runtimeState\":\"Failed\","
            + $"\"consecutiveFailures\":3,\"lastSuccessUtc\":\"{failedAt:O}\",\"nextAttemptUtc\":\"{nextTry:O}\","
            + "\"lastErrorCode\":\"PermissionDenied\",\"lastErrorMessage\":\"访问被拒绝\"}]}";

        var hb = await client.SendAsync(Req(HttpMethod.Post, "/api/agents/heartbeat", heartbeat,
            ("X-Agent-Token", "demo-agent-token")));
        using var hbDoc = JsonDocument.Parse(await OkBodyAsync(hb, "POST /api/agents/heartbeat（模块健康明细）"));
        var serverId = hbDoc.RootElement.GetProperty("serverId").GetInt64();

        // 模块清单接口要求 SystemAdmin（Web 管理路由）
        var modulesResp = await client.SendAsync(Req(HttpMethod.Get, $"/api/server-nodes/{serverId}/agent-modules", null, ("X-Role", "SystemAdmin")));
        using var modulesDoc = JsonDocument.Parse(await OkBodyAsync(modulesResp, "GET agent-modules"));
        var iisLog = modulesDoc.RootElement.GetProperty("items").EnumerateArray()
            .Single(x => x.GetProperty("moduleKey").GetString() == "IisTraffic");

        Assert.Equal("Failed", iisLog.GetProperty("runtimeState").GetString());
        Assert.Equal(3, iisLog.GetProperty("consecutiveFailures").GetInt32());
        Assert.Equal("PermissionDenied", iisLog.GetProperty("lastErrorCode").GetString());
        Assert.False(string.IsNullOrWhiteSpace(iisLog.GetProperty("lastSuccessUtc").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(iisLog.GetProperty("nextAttemptUtc").GetString()));

        // 落库也要落（不只是透传）
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MonitoringDbContext>();
        var row = await db.AgentModuleRuntimeStatuses
            .SingleAsync(x => x.ServerNodeId == serverId && x.ModuleKey == "IisTraffic");
        Assert.Equal(3, row.ConsecutiveFailures);
        Assert.Equal("PermissionDenied", row.LastErrorCode);
        Assert.NotNull(row.LastSuccessUtc);
        Assert.NotNull(row.NextAttemptUtc);
    }

    [Fact]
    public async Task Ingest_WhenMonitoringAgentHttpDataPlaneIsDisabled_ReturnsGone()
    {
        using var disabledFactory = _factory.WithWebHostBuilder(builder =>
            builder.UseSetting("Monitoring:HttpMonitoringAgentIngestEnabled", "false"));
        var client = disabledFactory.CreateClient();
        var body = "{\"batchId\":\"disabled-http-" + Guid.NewGuid().ToString("N")
                   + "\",\"agentId\":\"WFE01\",\"items\":[{\"type\":\"server_perf\",\"payload\":{}}]}";

        var response = await client.SendAsync(Req(HttpMethod.Post, "/api/ingest/batch", body,
            ("X-Agent-Token", "demo-agent-token")));

        Assert.Equal(HttpStatusCode.Gone, response.StatusCode);
    }

    [Fact]
    public async Task AgentIdentity_HeartbeatRejectsImpersonation_AndIngestStampsBoundServerId()
    {
        var client = _factory.CreateClient();
        const string heartbeat = "{\"agentId\":\"WFE01\",\"serverName\":\"WFE01\",\"serverRole\":\"WFE\",\"status\":\"Healthy\","
                                 + "\"agentCpuPercent\":9.5,\"agentPrivateMemoryMb\":2048,\"agentResourceLimited\":false,"
                                 + "\"iisUnreadBytes\":12345,\"ulsUnreadBytes\":678,\"iisCursorLagSeconds\":12,\"ulsCursorLagSeconds\":4,"
                                 + "\"spoolBytes\":4567,\"spoolBatchCount\":3,\"iisLinesProcessed\":100000,\"iisBytesProcessed\":20000000,"
                                 + "\"ulsLinesProcessed\":50000,\"ulsBytesProcessed\":9000000}";
        var heartbeatResponse = await client.SendAsync(Req(HttpMethod.Post, "/api/agents/heartbeat", heartbeat,
            ("X-Agent-Token", "demo-agent-token")));
        await OkBodyAsync(heartbeatResponse, "POST /api/agents/heartbeat");
        using var heartbeatDoc = await Json(heartbeatResponse);
        var serverId = heartbeatDoc.RootElement.GetProperty("serverId").GetInt64();
        Assert.True(serverId > 0);

        using (var agentsDoc = await Json(await client.GetAsync("/api/agents")))
        {
            var node = agentsDoc.RootElement.GetProperty("items").EnumerateArray()
                .Single(x => x.GetProperty("id").GetInt64() == serverId);
            Assert.Equal(12345, node.GetProperty("iisUnreadBytes").GetInt64());
            Assert.Equal(3, node.GetProperty("spoolBatchCount").GetInt32());
            Assert.Equal(9.5, node.GetProperty("agentCpuPercent").GetDouble());
        }

        var impersonation = await client.SendAsync(Req(HttpMethod.Post, "/api/agents/heartbeat",
            "{\"agentId\":\"WFE02\",\"serverName\":\"WFE02\",\"status\":\"Healthy\"}",
            ("X-Agent-Token", "demo-agent-token")));
        Assert.Equal(HttpStatusCode.Forbidden, impersonation.StatusCode);

        var batchId = "BOUND-" + Guid.NewGuid().ToString("N");
        var lineKey = "BOUND-LINE-" + Guid.NewGuid().ToString("N");
        var body = $"{{\"batchId\":\"{batchId}\",\"agentId\":\"WFE01\",\"items\":[{{\"type\":\"iis_request\",\"payload\":{{\"serverId\":999999,\"requestTime\":\"2026-05-31T10:00:00Z\",\"uriStem\":\"/bound.aspx\",\"statusCode\":200,\"timeTakenMs\":1,\"bytesSent\":1,\"lineKey\":\"{lineKey}\"}}}}]}}";
        var ingest = await client.SendAsync(Req(HttpMethod.Post, "/api/ingest/batch", body,
            ("X-Agent-Token", "demo-agent-token")));
        await OkBodyAsync(ingest, "POST /api/ingest/batch（绑定 serverId）");

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MonitoringDbContext>();
        var storedServerId = await db.IisRequestRaws
            .Where(x => x.LineKey == lineKey)
            .Select(x => x.ServerId)
            .SingleAsync();
        Assert.Equal(serverId, storedServerId);
        var storedNode = await db.ServerNodes.SingleAsync(x => x.Id == serverId);
        Assert.Equal(12345, storedNode.IisUnreadBytes);
        Assert.Equal(678, storedNode.UlsUnreadBytes);
        Assert.Equal(2048, storedNode.AgentPrivateMemoryMb);
        Assert.Equal(100000, storedNode.IisLinesProcessed);
    }
}
