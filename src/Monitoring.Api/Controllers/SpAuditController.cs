using Microsoft.AspNetCore.Mvc;
using Monitoring.Api.Services;

namespace Monitoring.Api.Controllers;

/// <summary>
/// SharePoint 用户操作审计（设计文档审计采集）。对象级"谁对哪个文件做了什么动作"。
/// 数据来自 SharePoint 审计日志（SPAuditQuery），经 Archive.Agent 上报。仅 SystemAdmin 可查（敏感数据）。
/// </summary>
[ApiController]
[Route("api/sp-audit")]
public sealed class SpAuditController : ApiControllerBase
{
    private readonly SpAuditService _svc;
    public SpAuditController(SpAuditService svc) => _svc = svc;

    [HttpGet]
    public async Task<IActionResult> Query(
        [FromQuery] string? user, [FromQuery] string? category, [FromQuery] string? eventType,
        [FromQuery] string? doc, [FromQuery] int withinMinutes = 1440,
        [FromQuery] int page = 1, [FromQuery] int pageSize = 50)
    {
        if (!IsSystemAdmin) return ForbiddenResult();
        return Ok(await _svc.QueryAsync(user, category, eventType, doc, withinMinutes, page, pageSize));
    }

    [HttpGet("overview")]
    public async Task<IActionResult> Overview([FromQuery] int withinMinutes = 1440)
    {
        if (!IsSystemAdmin) return ForbiddenResult();
        return Ok(await _svc.OverviewAsync(withinMinutes));
    }

    /// <summary>View 访问热度：Top10 热门文档 / 活跃用户（基于聚合表）。</summary>
    [HttpGet("view-heat")]
    public async Task<IActionResult> ViewHeat([FromQuery] int withinMinutes = 1440)
    {
        if (!IsSystemAdmin) return ForbiddenResult();
        return Ok(await _svc.ViewHeatAsync(withinMinutes));
    }

    /// <summary>View 访问明细：按文档查"谁看了多少次"，或按用户查"看了哪些文档"。</summary>
    [HttpGet("view-detail")]
    public async Task<IActionResult> ViewDetail(
        [FromQuery] string? doc, [FromQuery] string? user, [FromQuery] int withinMinutes = 10080,
        [FromQuery] int page = 1, [FromQuery] int pageSize = 50)
    {
        if (!IsSystemAdmin) return ForbiddenResult();
        return Ok(await _svc.ViewDetailAsync(doc, user, withinMinutes, page, pageSize));
    }
}
