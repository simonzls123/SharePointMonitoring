using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Monitoring.Infrastructure;

namespace Monitoring.Api.Controllers;

/// <summary>
/// 审计日志查询（设计文档 15.4）。此前 audit_log 只有写入侧无查询入口，运维只能直连库 SELECT。
/// 仅 SystemAdmin 可查；支持按操作者/动作/对象/时间过滤与分页。
/// </summary>
[ApiController]
[Route("api/audit")]
public sealed class AuditController : ApiControllerBase
{
    private readonly MonitoringDbContext _db;
    public AuditController(MonitoringDbContext db) => _db = db;

    [HttpGet]
    public async Task<IActionResult> List(
        [FromQuery] string? actor, [FromQuery] string? action, [FromQuery] string? objectType,
        [FromQuery] DateTime? from, [FromQuery] DateTime? to,
        [FromQuery] int page = 1, [FromQuery] int pageSize = 50)
    {
        if (!IsSystemAdmin) return ForbiddenResult();
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 500);

        var q = _db.AuditLogs.AsQueryable();
        if (!string.IsNullOrWhiteSpace(actor)) q = q.Where(a => a.Actor.Contains(actor));
        if (!string.IsNullOrWhiteSpace(action)) q = q.Where(a => a.Action == action);
        if (!string.IsNullOrWhiteSpace(objectType)) q = q.Where(a => a.ObjectType == objectType);
        if (from.HasValue) q = q.Where(a => a.CreatedAt >= from.Value);
        if (to.HasValue) q = q.Where(a => a.CreatedAt < to.Value);

        var total = await q.CountAsync();
        var items = await q.OrderByDescending(a => a.Id)
            .Skip((page - 1) * pageSize).Take(pageSize)
            .Select(a => new { a.Id, a.Actor, a.Action, a.ObjectType, a.ObjectId, a.Detail, a.CreatedAt })
            .ToListAsync();

        return Ok(new { total, page, pageSize, items });
    }
}
