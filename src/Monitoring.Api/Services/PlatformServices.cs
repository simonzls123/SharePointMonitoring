using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Monitoring.Infrastructure;
using Monitoring.Infrastructure.Entities;

namespace Monitoring.Api.Services;

public sealed record AgentAuthentication(AgentToken Token, ServerNode? ServerNode);

/// <summary>Agent Token 认证（设计文档 15.2）。中心存 token 的 SHA256 hash。</summary>
public sealed class AgentAuthService
{
    private readonly MonitoringDbContext _db;
    public AgentAuthService(MonitoringDbContext db) => _db = db;

    public static string HashToken(string token)
    {
        using var sha = SHA256.Create();
        var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(token));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    public async Task<bool> ValidateAsync(string? token)
        => await AuthenticateAsync(token) != null;

    /// <summary>
    /// 验证 Token 并返回其授权身份。保留 ValidateAsync 供旧归档协议使用；
    /// Monitoring.Agent 心跳/采集必须进一步要求 ServerNode 非空且 AgentId 匹配。
    /// </summary>
    public async Task<AgentAuthentication?> AuthenticateAsync(string? token)
    {
        if (string.IsNullOrWhiteSpace(token)) return null;
        var hash = HashToken(token);
        var now = DateTime.UtcNow;
        var agentToken = await _db.AgentTokens.FirstOrDefaultAsync(t =>
            t.TokenHash == hash && t.Enabled && (t.ExpiresAt == null || t.ExpiresAt > now));
        if (agentToken == null) return null;

        ServerNode? node = null;
        if (agentToken.ServerNodeId.HasValue)
            node = await _db.ServerNodes.FirstOrDefaultAsync(s => s.Id == agentToken.ServerNodeId.Value);
        return new AgentAuthentication(agentToken, node);
    }
}

/// <summary>审计写入（设计文档 15.4）。</summary>
public sealed class AuditService
{
    private readonly MonitoringDbContext _db;
    public AuditService(MonitoringDbContext db) => _db = db;

    public async Task WriteAsync(string actor, string action, string? objectType = null, string? objectId = null, string? detail = null)
    {
        _db.AuditLogs.Add(new AuditLog
        {
            Actor = string.IsNullOrEmpty(actor) ? "anonymous" : actor,
            Action = action,
            ObjectType = objectType,
            ObjectId = objectId,
            Detail = detail,
            CreatedAt = DateTime.UtcNow
        });
        await _db.SaveChangesAsync();
    }
}
