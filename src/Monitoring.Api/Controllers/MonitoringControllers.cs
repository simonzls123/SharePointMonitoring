using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Monitoring.Api.Contracts;
using Monitoring.Api.Services;
using Monitoring.Domain.Collection;
using Monitoring.Infrastructure;
using Monitoring.Infrastructure.Entities;

namespace Monitoring.Api.Controllers;

/// <summary>采集接收（设计文档 13.1）。需 Agent Token。</summary>
[ApiController]
[Route("api/ingest")]
public sealed class IngestController : ApiControllerBase
{
    private readonly IngestService _ingest;
    private readonly AgentAuthService _auth;
    private readonly bool _httpMonitoringAgentIngestEnabled;
    public IngestController(IngestService ingest, AgentAuthService auth, IConfiguration configuration)
    {
        _ingest = ingest;
        _auth = auth;
        // 老路（HTTP 摄取）必须关闭：新装默认 false，只留 Agent 直写 SQL 一条数据面（总 PRD v2 强制决策 6）。
        // 存量切换期需要临时保留时，由部署配置显式设为 true，全部切换验证后关闭并保持关闭。
        _httpMonitoringAgentIngestEnabled = configuration.GetValue("Monitoring:HttpMonitoringAgentIngestEnabled", false);
    }

    [HttpPost("batch")]
    [EnableRateLimiting("ingest")]
    public async Task<IActionResult> Batch([FromBody] IngestBatchRequest req)
    {
        var authentication = await _auth.AuthenticateAsync(AgentToken);
        if (authentication == null) return Unauthorized(new { message = "无效的 Agent Token" });

        if (!_httpMonitoringAgentIngestEnabled && IngestService.RequiresServerBinding(req))
            return StatusCode(StatusCodes.Status410Gone, new
            {
                message = "Monitoring.Agent HTTP 数据入口已关闭；请使用 SQL TVP 存储过程通道。心跳与站点配置 API 仍可用。"
            });

        AuthenticatedServerIdentity? serverIdentity = null;
        if (IngestService.RequiresServerBinding(req))
        {
            if (authentication.ServerNode == null)
                return Conflict(new { message = "Agent Token 尚未绑定 ServerNode，请先完成心跳绑定" });
            if (!string.Equals(req.AgentId, authentication.Token.AgentId, StringComparison.OrdinalIgnoreCase))
                return StatusCode(StatusCodes.Status403Forbidden,
                    new { message = "批次 AgentId 与 Token 授权身份不一致" });
            if (!string.Equals(authentication.ServerNode.AgentId, authentication.Token.AgentId,
                    StringComparison.OrdinalIgnoreCase))
                return Conflict(new { message = "Token 与 ServerNode 的 AgentId 绑定不一致，请管理员修复配置" });

            serverIdentity = new AuthenticatedServerIdentity(
                authentication.ServerNode.Id, authentication.ServerNode.EnvironmentId);
        }

        var result = await _ingest.IngestAsync(req, serverIdentity);
        return Ok(result);
    }
}

/// <summary>Agent 心跳与列表（设计文档 13.2 / 17.3）。</summary>
[ApiController]
[Route("api/agents")]
public sealed class AgentController : ApiControllerBase
{
    private readonly MonitoringDbContext _db;
    private readonly AgentAuthService _auth;
    private readonly FarmInventoryService _inventory;
    private readonly PlatformHealthService _platformHealth;
    public AgentController(
        MonitoringDbContext db,
        AgentAuthService auth,
        FarmInventoryService inventory,
        PlatformHealthService platformHealth)
    { _db = db; _auth = auth; _inventory = inventory; _platformHealth = platformHealth; }

    /// <summary>
    /// 农场盘点上报（容量风险数据生产者，2026-09-22 补齐）。
    ///
    /// 之前 `web_application` / `content_database` / `site_collection` / `site_daily_snapshot`
    /// 只有 DbSeeder 写种子（sp.contoso.local + 5-31 假用量），容量页/容量预警/站点风险评分
    /// 的容量维度全是假数据。农场侧采集器（Access.Collector 的 SOM 盘点源）把真实值推到这里。
    ///
    /// 鉴权：X-Agent-Token（agent_token 表）；environment 取 Token 绑定的 ServerNode 所属环境，
    /// 没绑定就退回"第一个启用环境"，绝不猜环境。
    /// </summary>
    [HttpPost("inventory")]
    public async Task<IActionResult> Inventory([FromBody] FarmInventoryRequest req, CancellationToken ct)
    {
        var authentication = await _auth.AuthenticateAsync(AgentToken);
        if (authentication == null) return Unauthorized(new { message = "无效的 Agent Token" });

        var environmentId = authentication.ServerNode?.EnvironmentId
            ?? await _db.Environments.Where(e => e.IsActive).OrderBy(e => e.Id).Select(e => (long?)e.Id).FirstOrDefaultAsync(ct);
        if (environmentId == null) return Conflict(new { message = "没有可用的环境配置（environment 表为空），无法归档盘点结果" });

        var result = await _inventory.ApplyAsync(req, environmentId.Value, ct);
        return Ok(result);
    }

    /// <summary>
    /// OM 平台健康快照上报（Access.Collector 的 SOM 源）：
    /// Health Analyzer 当前报告、Timer Job 历史、Search/Distributed Cache/WFE 服务实例。
    /// 计数可为 null，表示该源不可用；不能用 0 伪装“健康”。
    /// </summary>
    [HttpPost("platform-health")]
    public async Task<IActionResult> PlatformHealth([FromBody] PlatformHealthRequest req, CancellationToken ct)
    {
        var authentication = await _auth.AuthenticateAsync(AgentToken);
        if (authentication == null) return Unauthorized(new { message = "无效的 Agent Token" });

        var environmentId = authentication.ServerNode?.EnvironmentId
            ?? await _db.Environments.Where(e => e.IsActive).OrderBy(e => e.Id).Select(e => (long?)e.Id).FirstOrDefaultAsync(ct);
        if (environmentId == null) return Conflict(new { message = "没有可用的环境配置（environment 表为空）" });

        try
        {
            // Access.Collector 的 CollectorId 和中心 Token 的 AgentId 可能不是同一字符串；
            // Token 是实际授权边界，存储时以 Token 身份为准，避免把有效采集器误拒。
            var normalized = req with { AgentId = authentication.Token.AgentId };
            var result = await _platformHealth.ApplyAsync(normalized, environmentId.Value, authentication.Token.AgentId, ct);
            return Ok(result);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
    }

    /// <summary>自由文本入库前截断（列上限 2000）。</summary>
    private static string? Truncate(string? value, int max)
        => value is null || value.Length <= max ? value : value[..max];

    [HttpPost("heartbeat")]
    public async Task<IActionResult> Heartbeat([FromBody] HeartbeatRequest req)
    {
        var authentication = await _auth.AuthenticateAsync(AgentToken);
        if (authentication == null) return Unauthorized(new { message = "无效的 Agent Token" });
        if (!string.Equals(req.AgentId, authentication.Token.AgentId, StringComparison.OrdinalIgnoreCase))
            return StatusCode(StatusCodes.Status403Forbidden,
                new { message = "心跳 AgentId 与 Token 授权身份不一致" });

        var node = authentication.ServerNode;
        if (node == null)
        {
            if (authentication.Token.ServerNodeId.HasValue)
                return Conflict(new { message = "Token 绑定的 ServerNode 不存在，请管理员修复配置" });

            var candidates = await _db.ServerNodes
                .Where(s => s.AgentId == authentication.Token.AgentId)
                .Take(2)
                .ToListAsync();
            if (candidates.Count == 0)
                return Conflict(new
                {
                    message = "未找到与 Token AgentId 匹配的 ServerNode；请先在正确 Environment 中预配节点"
                });
            if (candidates.Count > 1)
                return Conflict(new { message = "存在重复 AgentId 的 ServerNode，无法安全绑定" });

            node = candidates[0];
            authentication.Token.ServerNodeId = node.Id;
        }
        if (!string.Equals(node.AgentId, authentication.Token.AgentId, StringComparison.OrdinalIgnoreCase))
            return Conflict(new { message = "Token 与 ServerNode 的 AgentId 绑定不一致，请管理员修复配置" });

        node.AgentVersion = req.AgentVersion;
        node.Status = req.Status ?? "Online";
        node.LastHeartbeat = DateTime.UtcNow;
        // AC-08：身份冲突状态（ServiceBlocked/IdentityConflict）落库，Web 可展示。
        // 自由文本一律截断入库，绝不让“字段过长”反过来把 agent 心跳打死（库列上限 2000）
        node.IdentityBlockReason = Truncate(req.IdentityBlockReason, 2000);
        node.AgentCpuPercent = req.AgentCpuPercent;
        node.AgentPrivateMemoryMb = req.AgentPrivateMemoryMb;
        node.AgentResourceLimited = req.AgentResourceLimited;
        node.IisUnreadBytes = req.IisUnreadBytes;
        node.UlsUnreadBytes = req.UlsUnreadBytes;
        node.IisCursorLagSeconds = req.IisCursorLagSeconds;
        node.UlsCursorLagSeconds = req.UlsCursorLagSeconds;
        node.SpoolBytes = req.SpoolBytes;
        node.SpoolBatchCount = req.SpoolBatchCount;
        node.IisLinesProcessed = req.IisLinesProcessed;
        node.IisBytesProcessed = req.IisBytesProcessed;
        node.UlsLinesProcessed = req.UlsLinesProcessed;
        node.UlsBytesProcessed = req.UlsBytesProcessed;
        // R1 模块化控制：回报已应用配置版本（总 PRD v2 9.3）。
        if (req.AppliedConfigVersion is { } appliedVersion)
        {
            node.AppliedConfigVersion = appliedVersion;
            node.LastConfigAppliedAt = DateTime.UtcNow;
        }
        await _db.SaveChangesAsync();

        // R1 模块化控制：心跳附带各模块运行状态，upsert 到 runtime 表（总 PRD v2 9.3/9.4）。
        if (req.Modules is { Length: > 0 })
        {
            foreach (var m in req.Modules)
            {
                if (!AgentModuleCatalog.IsValidModuleKey(m.ModuleKey)) continue;
                var existing = await _db.AgentModuleRuntimeStatuses
                    .FirstOrDefaultAsync(s => s.ServerNodeId == node.Id && s.ModuleKey == m.ModuleKey);
                if (existing == null)
                {
                    _db.AgentModuleRuntimeStatuses.Add(new AgentModuleRuntimeStatus
                    {
                        ServerNodeId = node.Id, ModuleKey = m.ModuleKey,
                        LocalEnabled = m.LocalEnabled, AllowRemoteOverride = m.AllowRemoteOverride,
                        RemoteOverrideMode = m.RemoteOverrideMode,
                        EffectiveEnabled = m.EffectiveEnabled, ConfigSource = m.ConfigSource,
                        RemoteControlState = m.RemoteControlState,
                        RuntimeState = m.RuntimeState, AppliedConfigVersion = req.AppliedConfigVersion,
                        // 运行健康明细必须落库，否则管理页只能看到"开关"看不到"为什么坏"
                        // （2026-09-23：Agent/SqlCollector 早就在上报这些字段，是这里漏接）
                        ConsecutiveFailures = m.ConsecutiveFailures ?? 0,
                        LastSuccessUtc = m.LastSuccessUtc,
                        LastAttemptUtc = m.LastAttemptUtc,
                        NextAttemptUtc = m.NextAttemptUtc,
                        LastErrorCode = Truncate(m.LastErrorCode, 50),
                        LastErrorMessage = Truncate(m.LastErrorMessage, 500),
                        UpdatedAt = DateTime.UtcNow
                    });
                }
                else
                {
                    existing.LocalEnabled = m.LocalEnabled;
                    existing.AllowRemoteOverride = m.AllowRemoteOverride;
                    existing.RemoteOverrideMode = m.RemoteOverrideMode;
                    existing.EffectiveEnabled = m.EffectiveEnabled;
                    existing.ConfigSource = m.ConfigSource;
                    existing.RemoteControlState = m.RemoteControlState;
                    existing.RuntimeState = m.RuntimeState;
                    existing.AppliedConfigVersion = req.AppliedConfigVersion;
                    existing.ConsecutiveFailures = m.ConsecutiveFailures ?? existing.ConsecutiveFailures;
                    existing.LastSuccessUtc = m.LastSuccessUtc ?? existing.LastSuccessUtc;
                    existing.LastAttemptUtc = m.LastAttemptUtc ?? existing.LastAttemptUtc;
                    existing.NextAttemptUtc = m.NextAttemptUtc;
                    if (m.LastErrorCode != null) existing.LastErrorCode = Truncate(m.LastErrorCode, 50);
                    else if ((m.ConsecutiveFailures ?? 0) == 0) existing.LastErrorCode = null; // 恢复后清掉错误码
                    if (m.LastErrorMessage != null) existing.LastErrorMessage = Truncate(m.LastErrorMessage, 500);
                    existing.UpdatedAt = DateTime.UtcNow;
                }
            }
            await _db.SaveChangesAsync();
        }
        return Ok(new
        {
            serverId = node.Id,
            environmentId = node.EnvironmentId,
            node.Status,
            agentId = authentication.Token.AgentId,
            desiredConfigVersion = node.DesiredConfigVersion
        });
    }

    [HttpGet]
    public async Task<IActionResult> List()
    {
        var items = await _db.ServerNodes
            .Select(s => new
            {
                s.Id,
                s.ServerName,
                s.ServerRole,
                s.AgentId,
                s.AgentVersion,
                s.Status,
                s.LastHeartbeat,
                s.AgentCpuPercent,
                s.AgentPrivateMemoryMb,
                s.AgentResourceLimited,
                s.IisUnreadBytes,
                s.UlsUnreadBytes,
                s.IisCursorLagSeconds,
                s.UlsCursorLagSeconds,
                s.SpoolBytes,
                s.SpoolBatchCount,
                s.IisLinesProcessed,
                s.IisBytesProcessed,
                s.UlsLinesProcessed,
                s.UlsBytesProcessed,
                s.IdentityBlockReason
            })
            .ToListAsync();
        return Ok(new { total = items.Count, items });
    }

    /// <summary>Agent 自助：配置版本查询（30s 轮询用，总 PRD v2 6.4）。</summary>
    [HttpGet("config/version")]
    public async Task<IActionResult> ConfigVersion()
    {
        var authentication = await _auth.AuthenticateAsync(AgentToken);
        if (authentication == null) return Unauthorized(new { message = "无效的 Agent Token" });
        var node = await _db.ServerNodes.FirstOrDefaultAsync(n => n.AgentId == authentication.Token.AgentId);
        return Ok(new { desiredConfigVersion = node?.DesiredConfigVersion ?? 0 });
    }

    /// <summary>Agent 自助：拉取自身全部模块期望配置（服务端白名单校验，不返回敏感参数）。</summary>
    [HttpGet("config")]
    public async Task<IActionResult> Config()
    {
        var authentication = await _auth.AuthenticateAsync(AgentToken);
        if (authentication == null) return Unauthorized(new { message = "无效的 Agent Token" });
        var node = await _db.ServerNodes.FirstOrDefaultAsync(n => n.AgentId == authentication.Token.AgentId);
        if (node == null) return NotFound(new { message = "未找到与 Token 绑定的 ServerNode" });
        var desired = await _db.AgentModuleDesiredConfigs
            .Where(c => c.ServerNodeId == node.Id)
            .OrderBy(c => c.ModuleKey)
            .ToListAsync();
        return Ok(new
        {
            desiredConfigVersion = node.DesiredConfigVersion,
            modules = desired.Select(c => new
            {
                moduleKey = c.ModuleKey,
                remoteOverrideMode = c.RemoteOverrideMode,
                // 仅下发白名单非敏感参数（R1 骨架：暂不下发 settings_json 内容）
                settings = string.IsNullOrWhiteSpace(c.SettingsJson) ? null : SafeModuleSettings(c.SettingsJson)
            })
        });
    }

    private static string? SafeModuleSettings(string settingsJson)
    {
        // 白名单：只允许纯 JSON 对象且键为已知非敏感参数名（InitialLookbackDays/IntervalSeconds/TopN）。
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(settingsJson);
            if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object) return null;
            var allowed = new[] { "InitialLookbackDays", "IntervalSeconds", "TopN" };
            var obj = new System.Text.Json.Nodes.JsonObject();
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (allowed.Contains(prop.Name) && prop.Value.ValueKind is System.Text.Json.JsonValueKind.Number or System.Text.Json.JsonValueKind.String)
                    obj[prop.Name] = System.Text.Json.Nodes.JsonNode.Parse(prop.Value.GetRawText());
            }
            return obj.Count > 0 ? obj.ToJsonString() : null;
        }
        catch (System.Text.Json.JsonException) { return null; }
    }

    /// <summary>
    /// 站点表下发（单一真相源）：Agent 启动时拉取，写本地 sites.json 供 IIS 日志按 URL 归属站点集。
    /// 站点维护只在中心一处（site_collection 表），不用每台 Agent 手工配 sites.json。
    /// host 为空表示该农场 IIS 日志未开 cs-host，按路径前缀归属。
    /// </summary>
    [HttpGet("sites")]
    public async Task<IActionResult> Sites()
    {
        var authentication = await _auth.AuthenticateAsync(AgentToken);
        if (authentication == null) return Unauthorized(new { message = "无效的 Agent Token" });
        if (authentication.ServerNode == null)
            return Conflict(new { message = "Agent Token 尚未绑定 ServerNode，请先完成心跳绑定" });

        var environmentId = authentication.ServerNode.EnvironmentId;
        var sites = await _db.SiteCollections.Where(s => s.IsActive && s.EnvironmentId == environmentId)
            .Select(s => new { siteCollectionId = s.Id, host = s.Host ?? "", path = s.Path, webApplicationId = s.WebApplicationId })
            .ToListAsync();
        return Ok(sites);
    }
}

/// <summary>看板（设计文档 13.3 / 14）。</summary>
[ApiController]
[Route("api/dashboard")]
public sealed class DashboardController : ApiControllerBase
{
    private readonly DashboardService _svc;
    public DashboardController(DashboardService svc) => _svc = svc;

    [HttpGet("overview")]
    public async Task<IActionResult> Overview() => Ok(await _svc.GetOverviewAsync());

    [HttpGet("sites")]
    public async Task<IActionResult> Sites([FromQuery] string? keyword, [FromQuery] string? recommendation, [FromQuery] int page = 1, [FromQuery] int pageSize = 20)
        => Ok(await _svc.GetSitesAsync(keyword, recommendation, page, pageSize));
}

/// <summary>Site 决策详情（设计文档 13.3）。</summary>
[ApiController]
[Route("api/sites")]
public sealed class SiteDecisionController : ApiControllerBase
{
    private readonly DashboardService _svc;
    public SiteDecisionController(DashboardService svc) => _svc = svc;

    [HttpGet("{id:long}/decision")]
    public async Task<IActionResult> Decision(long id)
    {
        var result = await _svc.GetSiteDecisionAsync(id);
        return result == null ? NotFound() : Ok(result);
    }
}

/// <summary>预警中心（设计文档 13.4）。</summary>
[ApiController]
[Route("api/alerts")]
public sealed class AlertController : ApiControllerBase
{
    private readonly AlertService _svc;
    public AlertController(AlertService svc) => _svc = svc;

    [HttpGet]
    public async Task<IActionResult> List([FromQuery] string? level, [FromQuery] string? status, [FromQuery] string? objectType, [FromQuery] string? keyword,
        [FromQuery] int page = 1, [FromQuery] int pageSize = 50)
        => Ok(await _svc.GetAlertsAsync(level, status, objectType, keyword, page, pageSize));

    [HttpPost("{id:long}/ack")]
    public async Task<IActionResult> Ack(long id, [FromBody] AckRequest req)
    {
        if (!CanHandleAlerts) return ForbiddenResult("处理预警需要 Operator / DBA / SPAdmin / SystemAdmin 角色（Viewer 只读）");
        return await _svc.AckAsync(id, req?.Comment, Actor) ? Ok() : NotFound();
    }

    [HttpPost("{id:long}/close")]
    public async Task<IActionResult> Close(long id, [FromBody] CloseRequest req)
    {
        if (!CanHandleAlerts) return ForbiddenResult("处理预警需要 Operator / DBA / SPAdmin / SystemAdmin 角色（Viewer 只读）");
        return await _svc.CloseAsync(id, req?.Reason, Actor) ? Ok() : NotFound();
    }
}

/// <summary>规则配置（设计文档 13.5）。修改需 SystemAdmin。</summary>
[ApiController]
[Route("api/rules")]
public sealed class RuleController : ApiControllerBase
{
    private readonly RuleService _svc;
    public RuleController(RuleService svc) => _svc = svc;

    [HttpGet]
    public async Task<IActionResult> List() => Ok(await _svc.GetRulesAsync());

    [HttpPut("{id:long}")]
    public async Task<IActionResult> Update(long id, [FromBody] RuleUpdateRequest req)
    {
        if (!IsSystemAdmin) return ForbiddenResult();
        return await _svc.UpdateRuleAsync(id, req, Actor) ? Ok() : NotFound();
    }
}

/// <summary>IIS/SQL 指标分析（设计文档 14.4 / 14.5）。</summary>
[ApiController]
[Route("api")]
public sealed class MetricsController : ApiControllerBase
{
    private readonly MonitoringDbContext _db;
    public MetricsController(MonitoringDbContext db) => _db = db;

    [HttpGet("iis/top-urls")]
    public async Task<IActionResult> TopUrls(
        [FromQuery] int top = 20,
        [FromQuery] int withinMinutes = 1440,
        [FromQuery] string? requestScope = null)
    {
        top = Math.Clamp(top, 1, 200);
        // 关联 Site URL；强制时间窗过滤（默认近 24h），避免无窗时全表扫 + 全表排序退化。
        // 长跨度趋势应查 rollup（hourly/daily）表而非 5min 明细。
        var since = DateTime.UtcNow.AddMinutes(-Math.Clamp(withinMinutes, 1, 43200));
        var q = _db.Request5minSummaries.Where(r => r.BucketStart >= since);
        switch (NormalizeRequestScope(requestScope))
        {
            case "business": q = q.Where(r => r.SiteCollectionId != null); break;
            case "unassigned": q = q.Where(r => r.SiteCollectionId == null); break;
        }
        var items = await (
            from r in q
            join site in _db.SiteCollections on r.SiteCollectionId equals site.Id into sj
            from site in sj.DefaultIfEmpty()
            orderby r.P95Ms descending
            select new
            {
                r.SiteCollectionId,
                SiteUrl = site != null ? site.Url : null,
                r.RequestType, r.RequestCount, r.P95Ms, r.P99Ms, r.Error5xxCount, r.BucketStart
            }).Take(top).ToListAsync();
        return Ok(new { items });
    }

    /// <summary>
    /// 近 7 天 IIS 访问趋势：5 分钟请求量、动态请求、5 分钟活跃用户代理并发、客户端 IP 数和 IIS 连接峰值。
    /// Site 范围与 Top/慢请求使用同一业务口径；“IIS 连接”来自服务器性能采样，是服务器连接数，不是用户并发。
    /// </summary>
    [HttpGet("iis/traffic-trend")]
    public async Task<IActionResult> TrafficTrend(
        [FromQuery] int withinMinutes = 1440,
        [FromQuery] string? requestScope = null,
        CancellationToken ct = default)
    {
        withinMinutes = Math.Clamp(withinMinutes, 5, 10080);
        var since = DateTime.UtcNow.AddMinutes(-withinMinutes);
        var normalizedScope = NormalizeRequestScope(requestScope);

        var requestQuery = _db.Request5minSummaries.AsNoTracking().Where(r => r.BucketStart >= since);
        if (normalizedScope == "business") requestQuery = requestQuery.Where(r => r.SiteCollectionId != null);
        if (normalizedScope == "unassigned") requestQuery = requestQuery.Where(r => r.SiteCollectionId == null);
        var requestRows = await requestQuery
            .GroupBy(r => r.BucketStart)
            .Select(g => new
            {
                BucketStart = g.Key,
                RequestCount = g.Sum(x => x.RequestCount),
                Error4xxCount = g.Sum(x => x.Error4xxCount),
                Error5xxCount = g.Sum(x => x.Error5xxCount),
                Status503Count = g.Sum(x => x.Status503Count),
                BytesSent = g.Sum(x => x.BytesSent)
            })
            .OrderBy(x => x.BucketStart)
            .ToListAsync(ct);

        var qualityQuery = _db.RequestQuality5mins.AsNoTracking().Where(r => r.BucketStart >= since);
        if (normalizedScope == "business") qualityQuery = qualityQuery.Where(r => r.SiteCollectionId != null);
        if (normalizedScope == "unassigned") qualityQuery = qualityQuery.Where(r => r.SiteCollectionId == null);
        var qualityRows = await qualityQuery
            .GroupBy(r => r.BucketStart)
            .Select(g => new
            {
                BucketStart = g.Key,
                DynamicRequestCount = g.Sum(x => x.DynamicRequestCount),
                StaticRequestCount = g.Sum(x => x.StaticRequestCount),
                Auth401Count = g.Sum(x => x.Auth401Count)
            })
            .ToDictionaryAsync(x => x.BucketStart, x => x, ct);

        var userQuery = _db.IisUserActivities.AsNoTracking().Where(r => r.BucketStart >= since);
        if (normalizedScope == "business") userQuery = userQuery.Where(r => r.SiteCollectionId != null);
        if (normalizedScope == "unassigned") userQuery = userQuery.Where(r => r.SiteCollectionId == null);
        var userRows = await userQuery
            .Select(r => new { r.BucketStart, r.Username, r.ClientIp, r.RequestCount })
            .ToListAsync(ct);
        var userBuckets = userRows
            .GroupBy(x => x.BucketStart)
            .ToDictionary(
                g => g.Key,
                g => new
                {
                    ActiveUsers = g.Where(x => !string.IsNullOrWhiteSpace(x.Username) && x.Username != "(anonymous)")
                        .Select(x => x.Username).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
                    ActiveClientIps = g.Where(x => !string.IsNullOrWhiteSpace(x.ClientIp) && x.ClientIp != "(unknown)")
                        .Select(x => x.ClientIp).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
                    AnonymousRequests = g.Where(x => x.Username == "(anonymous)").Sum(x => x.RequestCount)
                });

        var connRows = await _db.ServerPerfs.AsNoTracking()
            .Where(r => r.CollectTime >= since)
            .Select(r => new { r.CollectTime, r.IisCurrentConnections })
            .ToListAsync(ct);
        var connectionBuckets = connRows
            .GroupBy(x => FloorToFiveMinutes(x.CollectTime))
            .ToDictionary(g => g.Key, g => g.Max(x => x.IisCurrentConnections));

        var bucketStarts = requestRows.Select(x => x.BucketStart)
            .Concat(connectionBuckets.Keys)
            .Distinct()
            .OrderBy(x => x)
            .ToList();
        var items = bucketStarts.Select(bucket =>
        {
            var req = requestRows.FirstOrDefault(x => x.BucketStart == bucket);
            qualityRows.TryGetValue(bucket, out var quality);
            userBuckets.TryGetValue(bucket, out var users);
            var requestCount = req?.RequestCount ?? 0;
            var error5xx = req?.Error5xxCount ?? 0;
            return new
            {
                bucketStart = bucket,
                requestCount,
                dynamicRequestCount = quality?.DynamicRequestCount,
                staticRequestCount = quality?.StaticRequestCount,
                auth401Count = quality?.Auth401Count,
                activeUsers = users?.ActiveUsers,
                activeClientIps = users?.ActiveClientIps,
                anonymousRequests = users?.AnonymousRequests,
                averageRps = requestCount / 300m,
                error4xxCount = req?.Error4xxCount ?? 0,
                error5xxCount = error5xx,
                status503Count = req?.Status503Count ?? 0,
                bytesSent = req?.BytesSent ?? 0,
                peakIisConnections = connectionBuckets.TryGetValue(bucket, out var peakConnections)
                    ? peakConnections
                    : (int?)null
            };
        }).ToList();

        var totalRequests = items.Sum(x => x.requestCount);
        var total5xx = items.Sum(x => x.error5xxCount);
        return Ok(new
        {
            since,
            until = DateTime.UtcNow,
            withinMinutes,
            requestScope = normalizedScope,
            bucketMinutes = 5,
            summary = new
            {
                totalRequests,
                total5xx,
                error5xxRate = totalRequests == 0 ? 0 : Math.Round(total5xx * 100d / totalRequests, 2),
                peakRps = items.Count == 0 ? 0 : items.Max(x => x.averageRps),
                peakActiveUsers = items.Max(x => x.activeUsers) ?? 0,
                peakActiveClientIps = items.Max(x => x.activeClientIps) ?? 0,
                peakIisConnections = items.Max(x => x.peakIisConnections) ?? 0
            },
            note = "活跃用户是 5 分钟去重代理并发；IIS 连接是服务器级连接峰值，不等于用户并发。",
            items
        });
    }

    /// <summary>
    /// 慢请求逐条明细下钻（对标 APM）：返回真实 URL path / 用户名 / 客户端 IP / 耗时 / 状态码。
    /// 未脱敏时（Agent MaskSensitiveData=false）可直接定位"谁/哪个IP/哪个请求在拖慢系统"。
    /// </summary>
    [HttpGet("iis/slow-requests")]
    public async Task<IActionResult> SlowRequests(
        [FromQuery] int minMs = 2000, [FromQuery] long? siteId = null,
        [FromQuery] int withinMinutes = 1440, [FromQuery] int page = 1, [FromQuery] int pageSize = 50,
        [FromQuery] string? requestScope = null)
    {
        minMs = Math.Max(0, minMs);
        pageSize = Math.Clamp(pageSize, 1, 500);
        page = Math.Max(1, page);
        var since = DateTime.UtcNow.AddMinutes(-Math.Clamp(withinMinutes, 1, 43200));

        var q = _db.IisRequestRaws.Where(r => r.TimeTakenMs >= minMs && r.RequestTime >= since);
        if (siteId.HasValue) q = q.Where(r => r.SiteCollectionId == siteId);
        switch (NormalizeRequestScope(requestScope))
        {
            case "business": q = q.Where(r => r.SiteCollectionId != null); break;
            case "unassigned": q = q.Where(r => r.SiteCollectionId == null); break;
        }

        var total = await q.CountAsync();
        var rows = await (
            from r in q
            join site in _db.SiteCollections on r.SiteCollectionId equals site.Id into sj
            from site in sj.DefaultIfEmpty()
            orderby r.TimeTakenMs descending
            select new
            {
                r.RequestTime, r.CsMethod, r.UriStem, r.UriQuery, r.Action, r.Referer,
                r.Username, r.ClientIp, r.StatusCode, r.TimeTakenMs, r.BytesSent,
                r.RequestType, r.SiteCollectionId, SiteUrl = site != null ? site.Url : null
            })
            .Skip((page - 1) * pageSize).Take(pageSize).ToListAsync();
        return Ok(new { total, page, pageSize, items = rows });
    }

    /// <summary>
    /// IIS 请求范围：business=已映射到 SharePoint 站点；unassigned=中心自身 API 或尚未映射的请求；
    /// all/null=保持旧接口的全部请求行为。页面默认传 business，避免把内部监控流量混入 DMS 访问基线。
    /// </summary>
    private static string NormalizeRequestScope(string? requestScope)
        => (requestScope ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "business" => "business",
            "unassigned" => "unassigned",
            _ => "all"
        };

    private static DateTime FloorToFiveMinutes(DateTime value)
    {
        var ticks = TimeSpan.FromMinutes(5).Ticks;
        return new DateTime(value.Ticks - value.Ticks % ticks, value.Kind);
    }

    /// <summary>
    /// 用户文件访问/动作明细（基于 IIS 日志识别的 Action）。可按用户/动作/Site/时间窗过滤。
    /// 用于回答"谁对哪些文件做了什么(下载/上传/删除/搜索...)"——注意 CSOM/写操作的具体语义 IIS 不可见，
    /// 完整对象级审计请用 /api/sp-audit（SharePoint 审计日志）。
    /// </summary>
    [HttpGet("iis/user-activity")]
    public async Task<IActionResult> UserActivity(
        [FromQuery] string? user, [FromQuery] string? action, [FromQuery] long? siteId,
        [FromQuery] int withinMinutes = 1440, [FromQuery] int page = 1, [FromQuery] int pageSize = 50)
    {
        pageSize = Math.Clamp(pageSize, 1, 500);
        page = Math.Max(1, page);
        var since = DateTime.UtcNow.AddMinutes(-Math.Clamp(withinMinutes, 1, 43200));
        var q = _db.IisRequestRaws.Where(r => r.RequestTime >= since);
        if (!string.IsNullOrWhiteSpace(user)) q = q.Where(r => r.Username != null && r.Username.Contains(user));
        if (!string.IsNullOrWhiteSpace(action)) q = q.Where(r => r.Action == action);
        if (siteId.HasValue) q = q.Where(r => r.SiteCollectionId == siteId);

        var total = await q.CountAsync();
        var items = await (
            from r in q
            join site in _db.SiteCollections on r.SiteCollectionId equals site.Id into sj
            from site in sj.DefaultIfEmpty()
            orderby r.RequestTime descending
            select new { r.RequestTime, r.Username, r.ClientIp, r.Action, r.CsMethod, r.UriStem, r.UriQuery, r.StatusCode, r.TimeTakenMs, SiteUrl = site != null ? site.Url : null })
            .Skip((page - 1) * pageSize).Take(pageSize).ToListAsync();

        // 动作分布（该时间窗内，按 Action 计数）
        var byAction = await q.GroupBy(r => r.Action)
            .Select(g => new { action = g.Key ?? "Other", count = g.Count() })
            .OrderByDescending(x => x.count).ToListAsync();

        return Ok(new { total, page, pageSize, byAction, items });
    }

    [HttpGet("sql/overview")]
    public async Task<IActionResult> SqlOverview([FromQuery] int top = 20)
    {
        // 总 PRD v2 13.3：按"每目标（SQL Server 节点）最新完整批次"取数，禁止历史混合与无界拉取。
        // AC-15 修复（2026-08-07 评审）：原全局 Max(CollectTime) 在多节点时只显示最新节点的批次；
        // 改为按 sql_server_id 分组取各组最新批次，并返回每目标新鲜度（延迟秒数）供页面标记过期。
        top = Math.Clamp(top, 1, 200);
        var cutoff = DateTime.UtcNow.AddDays(-90);

        // 每目标最新批次时间（同一表内按 SqlServerId 分组）
        var sqlServerIds = await _db.ServerNodes.AsNoTracking()
            .Where(x => x.ServerRole == "SQL")
            .Select(x => x.Id)
            .ToListAsync();
        var latestConn = await _db.SqlConnections.AsNoTracking()
            .Where(c => c.CollectTime >= cutoff && sqlServerIds.Contains(c.SqlServerId))
            .GroupBy(c => c.SqlServerId)
            .Select(g => new { g.Key, Latest = g.Max(x => x.CollectTime) })
            .ToListAsync();
        var latestReq = await _db.SqlRequests.AsNoTracking()
            .Where(r => r.CollectTime >= cutoff && sqlServerIds.Contains(r.SqlServerId))
            .GroupBy(r => r.SqlServerId)
            .Select(g => new { g.Key, Latest = g.Max(x => x.CollectTime) })
            .ToListAsync();
        var latestWait = await _db.SqlWaitDeltas.AsNoTracking()
            .Where(w => w.BucketStart >= cutoff && sqlServerIds.Contains(w.SqlServerId))
            .GroupBy(w => w.SqlServerId)
            .Select(g => new { g.Key, Latest = g.Max(x => x.BucketStart) })
            .ToListAsync();
        var latestIo = await _db.SqlFileIos.AsNoTracking()
            .Where(f => f.CollectTime >= cutoff && sqlServerIds.Contains(f.SqlServerId))
            .GroupBy(f => f.SqlServerId)
            .Select(g => new { g.Key, Latest = g.Max(x => x.CollectTime) })
            .ToListAsync();

        var connections = new List<object>();
        foreach (var s in latestConn)
            connections.AddRange(await _db.SqlConnections.Where(c => c.SqlServerId == s.Key && c.CollectTime == s.Latest)
                .GroupBy(c => c.DatabaseName)
                .Select(g => new { database = g.Key, total = g.Sum(x => x.ConnectionCount) })
                .OrderByDescending(x => x.total).Take(top).ToListAsync());

        var requests = new List<object>();
        foreach (var s in latestReq)
            requests.AddRange(await _db.SqlRequests.Where(r => r.SqlServerId == s.Key && r.CollectTime == s.Latest)
                .OrderByDescending(r => r.BlockedSessions)
                .Select(r => new { r.DatabaseName, r.ActiveRequests, r.BlockedSessions, r.MaxBlockingSeconds })
                .Take(top).ToListAsync());

        var waits = new List<object>();
        foreach (var s in latestWait)
            waits.AddRange(await _db.SqlWaitDeltas.Where(w => w.SqlServerId == s.Key && w.BucketStart == s.Latest)
                .OrderByDescending(w => w.WaitTimeMsDelta)
                .Select(w => new { w.WaitType, w.WaitTimeMsDelta, w.WaitingTasksDelta })
                .Take(Math.Min(top, 50)).ToListAsync());

        var io = new List<object>();
        foreach (var s in latestIo)
            io.AddRange(await _db.SqlFileIos.Where(f => f.SqlServerId == s.Key && f.CollectTime == s.Latest)
                .OrderByDescending(f => f.ReadLatencyMs)
                .Select(f => new { f.DatabaseName, f.FileType, f.ReadLatencyMs, f.WriteLatencyMs })
                .Take(top).ToListAsync());

        // 每目标新鲜度：最新批次时间 + 距当前延迟秒数（页面可据此标记过期/无数据，AC-13/AC-15）。
        var now = DateTime.UtcNow;
        var freshness = new
        {
            connections = latestConn.Select(s => new { serverId = s.Key, collectTime = s.Latest, lagSeconds = (int)(now - s.Latest).TotalSeconds }).ToList(),
            requests = latestReq.Select(s => new { serverId = s.Key, collectTime = s.Latest, lagSeconds = (int)(now - s.Latest).TotalSeconds }).ToList(),
            waits = latestWait.Select(s => new { serverId = s.Key, collectTime = s.Latest, lagSeconds = (int)(now - s.Latest).TotalSeconds }).ToList(),
            io = latestIo.Select(s => new { serverId = s.Key, collectTime = s.Latest, lagSeconds = (int)(now - s.Latest).TotalSeconds }).ToList()
        };
        return Ok(new { connections, requests, waits, io, freshness });
    }

    /// <summary>Top SQL（按累计 CPU 排名，含执行计划）。最近一批采集。</summary>
    [HttpGet("sql/top-queries")]
    public async Task<IActionResult> TopQueries([FromQuery] int top = 20)
    {
        top = Math.Clamp(top, 1, 100);
        var targets = await _db.SqlTopQueries.AsNoTracking()
            .GroupBy(q => q.SqlServerId)
            .Select(g => new { SqlServerId = g.Key, CollectTime = g.Max(x => x.CollectTime) })
            .ToListAsync();
        var items = new List<object>();
        foreach (var target in targets)
            items.AddRange((await _db.SqlTopQueries.AsNoTracking()
                .Where(q => q.SqlServerId == target.SqlServerId && q.CollectTime == target.CollectTime)
                .OrderByDescending(q => q.TotalWorkerTimeMs)
                .Select(q => new { q.SqlServerId, q.QueryHash, q.DatabaseName, q.ExecutionCount, q.TotalWorkerTimeMs,
                    q.TotalElapsedTimeMs, q.TotalLogicalReads, q.AvgWorkerTimeMs, q.AvgElapsedTimeMs, q.SqlText,
                    hasPlan = q.QueryPlanXml != null })
                .Take(top).ToListAsync()).Cast<object>());
        return Ok(new { collectTime = targets.Count == 0 ? (DateTime?)null : targets.Max(x => x.CollectTime), targets, items });
    }

    /// <summary>单条 Top SQL 的执行计划 XML。</summary>
    [HttpGet("sql/query-plan/{queryHash}")]
    public async Task<IActionResult> QueryPlan(string queryHash)
    {
        var row = await _db.SqlTopQueries.Where(q => q.QueryHash == queryHash)
            .OrderByDescending(q => q.CollectTime).FirstOrDefaultAsync();
        if (row?.QueryPlanXml == null) return NotFound();
        return Content(row.QueryPlanXml, "application/xml");
    }

    /// <summary>索引健康：缺失索引 / 碎片 / 过期统计信息。</summary>
    [HttpGet("sql/index-health")]
    public async Task<IActionResult> IndexHealth([FromQuery] string? kind, [FromQuery] int top = 50)
    {
        top = Math.Clamp(top, 1, 200);
        var targets = await _db.SqlIndexHealths.AsNoTracking()
            .GroupBy(x => x.SqlServerId)
            .Select(g => new { SqlServerId = g.Key, CollectTime = g.Max(x => x.CollectTime) })
            .ToListAsync();
        var items = new List<object>();
        foreach (var target in targets)
        {
            var q = _db.SqlIndexHealths.AsNoTracking()
                .Where(x => x.SqlServerId == target.SqlServerId && x.CollectTime == target.CollectTime);
            if (!string.IsNullOrWhiteSpace(kind)) q = q.Where(x => x.Kind == kind);
            var rows = await q.Select(x => new { x.SqlServerId, x.Kind, x.DatabaseName, x.ObjectName, x.IndexName, x.Metric, x.Detail }).ToListAsync();
            items.AddRange(rows.OrderByDescending(x => x.Metric).Take(top).Cast<object>());
        }
        return Ok(new { collectTime = targets.Count == 0 ? (DateTime?)null : targets.Max(x => x.CollectTime), targets, items });
    }

    /// <summary>AlwaysOn AG 副本健康与 send/redo 队列。</summary>
    [HttpGet("sql/ag")]
    public async Task<IActionResult> AlwaysOn()
    {
        var targets = await _db.SqlAgReplicas.AsNoTracking()
            .GroupBy(x => x.SqlServerId)
            .Select(g => new { SqlServerId = g.Key, CollectTime = g.Max(x => x.CollectTime) })
            .ToListAsync();
        var items = new List<object>();
        foreach (var target in targets)
            items.AddRange((await _db.SqlAgReplicas.AsNoTracking()
                .Where(x => x.SqlServerId == target.SqlServerId && x.CollectTime == target.CollectTime)
                .Select(x => new { x.SqlServerId, x.AgName, x.ReplicaServer, x.DatabaseName, x.Role, x.SynchronizationState,
                    x.SynchronizationHealth, x.SendQueueKb, x.RedoQueueKb })
                .ToListAsync()).Cast<object>());
        return Ok(new { collectTime = targets.Count == 0 ? (DateTime?)null : targets.Max(x => x.CollectTime), targets, items });
    }
}
