using Microsoft.AspNetCore.Mvc;

namespace Monitoring.Api.Controllers;

/// <summary>
/// 控制器基类。统一从请求头读取操作者、角色与 Agent Token。
/// 生产环境应对接 Windows 认证/AD；此处用请求头简化（设计文档 15.1）。
/// </summary>
public abstract class ApiControllerBase : ControllerBase
{
    protected string Actor
    {
        get
        {
            if (User?.Identity?.IsAuthenticated == true && !string.IsNullOrWhiteSpace(User.Identity.Name))
                return User.Identity.Name!;
            return Request.Headers.TryGetValue("X-User", out var v) && !string.IsNullOrEmpty(v) ? v.ToString() : "anonymous";
        }
    }
    protected string? Role => Request.Headers.TryGetValue("X-Role", out var v) ? v.ToString() : null;
    protected string? AgentToken => Request.Headers.TryGetValue("X-Agent-Token", out var v) ? v.ToString() : null;

    /// <summary>客户端 IP（审计用；反向代理场景应改读 X-Forwarded-For）。</summary>
    protected string? ClientIp
        => Request.Headers.TryGetValue("X-Forwarded-For", out var v) && !string.IsNullOrWhiteSpace(v)
            ? v.ToString().Split(',')[0].Trim()
            : HttpContext.Connection.RemoteIpAddress?.ToString();

    /// <summary>User-Agent（审计用）。</summary>
    protected string? ClientUserAgent
        => Request.Headers.TryGetValue("User-Agent", out var v) ? v.ToString() : null;

    protected bool IsSystemAdmin => string.Equals(Role, "SystemAdmin", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 是否可处理预警（确认/关闭）。
    /// 现场缺陷（2026-09-22）：`api/alerts/{id}/ack|close` 原先**没有任何角色校验**，
    /// 只读角色 Viewer 实测也能确认/关闭预警（200），会把预警"关掉"并污染 MTTA/MTTR。
    /// 这里显式定义：SystemAdmin / Operator / DBA / SPAdmin 可处理；Viewer 只读；
    /// 角色头缺失或未知一律拒绝（fail-closed，避免"没写角色=放行"）。
    /// </summary>
    protected bool CanHandleAlerts =>
        Role is not null && (
            string.Equals(Role, "SystemAdmin", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(Role, "Operator", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(Role, "DBA", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(Role, "SPAdmin", StringComparison.OrdinalIgnoreCase));

    /// <summary>返回 403（不触发认证质询，避免无认证方案时 500）。</summary>
    protected IActionResult ForbiddenResult(string? message = null)
        => StatusCode(403, new { message = message ?? "需要 SystemAdmin 权限" });
}
