using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Monitoring.Api.Contracts;
using Monitoring.Domain.Collection;
using Monitoring.Infrastructure;
using Monitoring.Infrastructure.Entities;

namespace Monitoring.Api.Controllers;

/// <summary>
/// 模块三态控制（总 PRD v2 第 9 章，R1）。Web 管理路由使用 serverNodeId；
/// Agent 自助接口在 AgentController（/api/agents/*），不接受路径自报节点归属。
/// </summary>
[ApiController]
[Route("api/server-nodes")]
public sealed class AgentModulesController : ApiControllerBase
{
    private readonly MonitoringDbContext _db;
    public AgentModulesController(MonitoringDbContext db) { _db = db; }

    private static string ModuleAgentTypeForRole(string? role)
        => role != null && role.Contains("SQL", StringComparison.OrdinalIgnoreCase)
            ? AgentModuleCatalog.SqlCollectorType
            : AgentModuleCatalog.MonitoringAgentType;

    /// <summary>Web 管理：查询节点全部模块的 期望/实际 状态（无 desired 记录 = Inherit）。</summary>
    [HttpGet("{serverNodeId:long}/agent-modules")]
    public async Task<IActionResult> ListModules(long serverNodeId)
    {
        if (!IsSystemAdmin) return ForbiddenResult();
        var node = await _db.ServerNodes.FirstOrDefaultAsync(n => n.Id == serverNodeId);
        if (node == null) return NotFound(new { message = "ServerNode 不存在" });

        var agentType = ModuleAgentTypeForRole(node.ServerRole);
        var desired = await _db.AgentModuleDesiredConfigs.Where(c => c.ServerNodeId == serverNodeId).ToListAsync();
        var runtime = await _db.AgentModuleRuntimeStatuses.Where(s => s.ServerNodeId == serverNodeId).ToListAsync();

        var items = AgentModuleCatalog.All.Values
            .Where(d => d.AgentType == agentType)
            .OrderBy(d => d.ModuleKey)
            .Select(def =>
            {
                var d = desired.FirstOrDefault(x => x.ModuleKey == def.ModuleKey);
                var r = runtime.FirstOrDefault(x => x.ModuleKey == def.ModuleKey);
                return new
                {
                    moduleKey = def.ModuleKey,
                    displayName = def.DisplayName,
                    isCore = def.IsCore,
                    defaultIntervalSeconds = def.DefaultIntervalSeconds,
                    remoteOverrideMode = d?.RemoteOverrideMode ?? "Inherit",
                    desiredConfigVersion = d?.ConfigVersion,
                    updatedBy = d?.UpdatedBy,
                    updatedAt = d?.UpdatedAt,
                    reason = d?.Reason,
                    settingsJson = d?.SettingsJson,
                    // Agent 心跳回报的实际状态
                    localEnabled = r?.LocalEnabled,
                    effectiveEnabled = r?.EffectiveEnabled,
                    configSource = r?.ConfigSource,
                    runtimeState = r?.RuntimeState,
                    appliedConfigVersion = r?.AppliedConfigVersion,
                    // 运行健康明细（2026-09-23 补齐）：排障要看"最后一次成功/失败几次/下次重试/错误码"
                    consecutiveFailures = r?.ConsecutiveFailures,
                    lastSuccessUtc = r?.LastSuccessUtc,
                    lastAttemptUtc = r?.LastAttemptUtc,
                    nextAttemptUtc = r?.NextAttemptUtc,
                    lastErrorCode = r?.LastErrorCode,
                    lastErrorMessage = r?.LastErrorMessage,
                    backlogBytes = r?.BacklogBytes,
                    cursorLagSeconds = r?.CursorLagSeconds
                };
            }).ToList();

        return Ok(new
        {
            serverNodeId,
            serverName = node.ServerName,
            serverRole = node.ServerRole,
            agentId = node.AgentId,
            agentType,
            desiredConfigVersion = node.DesiredConfigVersion,
            appliedConfigVersion = node.AppliedConfigVersion,
            lastConfigUpdatedAt = node.LastConfigUpdatedAt,
            lastConfigAppliedAt = node.LastConfigAppliedAt,
            items
        });
    }

    /// <summary>Web 管理：设置单模块三态（乐观并发 ExpectedVersion；变更写 audit_log）。</summary>
    [HttpPut("{serverNodeId:long}/agent-modules/{moduleKey}")]
    public async Task<IActionResult> SetModule(long serverNodeId, string moduleKey, [FromBody] SetModuleRequest req)
    {
        if (!IsSystemAdmin) return ForbiddenResult();
        if (!AgentModuleCatalog.IsValidModuleKey(moduleKey))
            return BadRequest(new { message = $"未知模块键：{moduleKey}" });
        var mode = AgentModuleCatalog.ParseOverrideMode(req.RemoteOverrideMode);

        var node = await _db.ServerNodes.FirstOrDefaultAsync(n => n.Id == serverNodeId);
        if (node == null) return NotFound(new { message = "ServerNode 不存在" });
        if (req.ExpectedVersion > 0 && node.DesiredConfigVersion != req.ExpectedVersion)
            return Conflict(new
            {
                message = "配置版本已变化（期望 " + req.ExpectedVersion + "，当前 " + node.DesiredConfigVersion + "），请刷新后重试",
                currentVersion = node.DesiredConfigVersion
            });

        var agentType = ModuleAgentTypeForRole(node.ServerRole);
        if (!AgentModuleCatalog.IsValidForAgentType(agentType, moduleKey))
            return BadRequest(new { message = $"模块 {moduleKey} 不适用于 {agentType} 节点" });

        // AC-04：本地锁（LocalLocked）——Agent 心跳上报 allowRemoteOverride=false 时，Web 更新返回 409。
        var runtimeLock = await _db.AgentModuleRuntimeStatuses
            .FirstOrDefaultAsync(s => s.ServerNodeId == serverNodeId && s.ModuleKey == moduleKey);
        if (runtimeLock is { AllowRemoteOverride: false })
            return Conflict(new
            {
                message = $"模块 {moduleKey} 被本地锁定（LocalLocked）：AllowRemoteOverride=false，Web 无法远程覆盖，请在目标服务器本地配置修改",
                moduleKey,
                localLocked = true
            });
        // AC-04：本地关闭远程通道（RemoteConfiguration=false → LocalControlOnly）时，Web 修改返回 409 LocalPolicyBlocked。
        if (runtimeLock is { ConfigSource: "LocalControlOnly" })
            return Conflict(new
            {
                message = $"节点已本地关闭远程配置通道（LocalControlOnly）：Web 无法远程覆盖模块 {moduleKey}，请在目标服务器本地配置修改",
                moduleKey,
                localPolicyBlocked = true
            });

        var now = DateTime.UtcNow;
        node.DesiredConfigVersion += 1;
        node.LastConfigUpdatedAt = now;

        var existing = await _db.AgentModuleDesiredConfigs
            .FirstOrDefaultAsync(c => c.ServerNodeId == serverNodeId && c.ModuleKey == moduleKey);
        if (existing == null)
        {
            _db.AgentModuleDesiredConfigs.Add(new AgentModuleDesiredConfig
            {
                ServerNodeId = serverNodeId,
                ModuleKey = moduleKey,
                RemoteOverrideMode = mode,
                SettingsJson = req.SettingsJson,
                ConfigVersion = node.DesiredConfigVersion,
                UpdatedBy = Actor,
                UpdatedAt = now,
                Reason = req.Reason
            });
        }
        else
        {
            existing.RemoteOverrideMode = mode;
            existing.SettingsJson = req.SettingsJson;
            existing.ConfigVersion = node.DesiredConfigVersion;
            existing.UpdatedBy = Actor;
            existing.UpdatedAt = now;
            existing.Reason = req.Reason;
        }

        _db.AuditLogs.Add(new AuditLog
        {
            Actor = Actor,
            Action = "SetAgentModule",
            ObjectType = $"server-node:{serverNodeId}",
            ObjectId = moduleKey,
            Detail = $"mode={mode}, reason={req.Reason}, version={node.DesiredConfigVersion}",
            CreatedAt = now
        });
        await _db.SaveChangesAsync();
        return Ok(new { desiredConfigVersion = node.DesiredConfigVersion, moduleKey, remoteOverrideMode = mode });
    }

    /// <summary>Web 管理：批量设置（二次确认由前端完成）。</summary>
    [HttpPut("agent-modules/batch")]
    public async Task<IActionResult> SetModulesBatch([FromBody] BatchSetModulesRequest req)
    {
        if (!IsSystemAdmin) return ForbiddenResult();
        var results = new List<object>();
        foreach (var item in req.Items)
        {
            var result = await ApplyModule(item.ServerNodeId, item.ModuleKey, item.Request, quiet: true);
            results.Add(new { item.ServerNodeId, item.ModuleKey, ok = result.Ok, message = result.Message });
        }
        return Ok(new { results });
    }

    private async Task<(bool Ok, string Message)> ApplyModule(long serverNodeId, string moduleKey, SetModuleRequest req, bool quiet)
    {
        if (!AgentModuleCatalog.IsValidModuleKey(moduleKey))
            return (false, $"未知模块键：{moduleKey}");
        var node = await _db.ServerNodes.FirstOrDefaultAsync(n => n.Id == serverNodeId);
        if (node == null) return (false, "ServerNode 不存在");
        if (req.ExpectedVersion > 0 && node.DesiredConfigVersion != req.ExpectedVersion)
            return (false, $"配置版本冲突：期望 {req.ExpectedVersion}，当前 {node.DesiredConfigVersion}");

        var mode = AgentModuleCatalog.ParseOverrideMode(req.RemoteOverrideMode);
        var now = DateTime.UtcNow;

        // AC-04：batch 路径同样执行本地策略校验（LocalLocked / LocalControlOnly），不得绕过。
        var runtimeLock = await _db.AgentModuleRuntimeStatuses
            .FirstOrDefaultAsync(s => s.ServerNodeId == serverNodeId && s.ModuleKey == moduleKey);
        if (runtimeLock is { AllowRemoteOverride: false })
            return (false, $"模块 {moduleKey} 被本地锁定（LocalLocked）：AllowRemoteOverride=false，Web 无法远程覆盖");
        if (runtimeLock is { ConfigSource: "LocalControlOnly" })
            return (false, $"节点已本地关闭远程配置通道（LocalControlOnly）：Web 无法远程覆盖模块 {moduleKey}");

        node.DesiredConfigVersion += 1;
        node.LastConfigUpdatedAt = now;

        var existing = await _db.AgentModuleDesiredConfigs
            .FirstOrDefaultAsync(c => c.ServerNodeId == serverNodeId && c.ModuleKey == moduleKey);
        if (existing == null)
        {
            _db.AgentModuleDesiredConfigs.Add(new AgentModuleDesiredConfig
            {
                ServerNodeId = serverNodeId, ModuleKey = moduleKey, RemoteOverrideMode = mode,
                SettingsJson = req.SettingsJson, ConfigVersion = node.DesiredConfigVersion,
                UpdatedBy = Actor, UpdatedAt = now, Reason = req.Reason
            });
        }
        else
        {
            existing.RemoteOverrideMode = mode; existing.SettingsJson = req.SettingsJson;
            existing.ConfigVersion = node.DesiredConfigVersion; existing.UpdatedBy = Actor;
            existing.UpdatedAt = now; existing.Reason = req.Reason;
        }
        _db.AuditLogs.Add(new AuditLog
        {
            Actor = Actor, Action = "SetAgentModule", ObjectType = $"server-node:{serverNodeId}",
            ObjectId = moduleKey, Detail = $"mode={mode}, reason={req.Reason}, version={node.DesiredConfigVersion}",
            CreatedAt = now
        });
        await _db.SaveChangesAsync();
        return (true, $"ok, version={node.DesiredConfigVersion}");
    }
}

public sealed record BatchSetModulesRequest(BatchSetModuleItem[] Items);
public sealed record BatchSetModuleItem(long ServerNodeId, string ModuleKey, SetModuleRequest Request);
