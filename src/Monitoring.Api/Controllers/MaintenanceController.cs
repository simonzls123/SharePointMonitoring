using Microsoft.AspNetCore.Mvc;
using Monitoring.Api.Contracts;
using Monitoring.Api.Services;

namespace Monitoring.Api.Controllers;

/// <summary>维护窗口 / 临时静默（设计文档运维）。修改需 SystemAdmin。</summary>
[ApiController]
[Route("api/maintenance")]
public sealed class MaintenanceController : ApiControllerBase
{
    private readonly MaintenanceService _svc;
    public MaintenanceController(MaintenanceService svc) => _svc = svc;

    [HttpGet]
    public async Task<IActionResult> List([FromQuery] bool activeOnly = false) => Ok(await _svc.ListAsync(activeOnly));

    [HttpPost]
    public async Task<IActionResult> Create([FromBody] MaintenanceWindowRequest req)
    {
        if (!IsSystemAdmin) return ForbiddenResult();
        if (req.EndUtc <= req.StartUtc) return BadRequest(new { message = "结束时间必须晚于开始时间" });
        var w = await _svc.CreateAsync(req.Name, req.ScopeObjectType, req.ScopeObjectId, req.StartUtc, req.EndUtc, req.Reason, Actor);
        return Ok(new { w.Id });
    }

    /// <summary>临时静默某对象 N 小时（处置过程中的标准操作）。</summary>
    [HttpPost("silence")]
    public async Task<IActionResult> Silence([FromBody] SilenceRequest req)
    {
        if (!IsSystemAdmin) return ForbiddenResult();
        var w = await _svc.SilenceAsync(req.ObjectType, req.ObjectId, req.Hours ?? 2, req.Reason, Actor);
        return Ok(new { w.Id, w.EndUtc });
    }

    [HttpDelete("{id:long}")]
    public async Task<IActionResult> Delete(long id)
    {
        if (!IsSystemAdmin) return ForbiddenResult();
        return await _svc.DeleteAsync(id, Actor) ? Ok() : NotFound();
    }
}

/// <summary>预警 SLA 统计（MTTA/MTTR）。</summary>
[ApiController]
[Route("api/alerts/stats")]
public sealed class AlertStatsController : ApiControllerBase
{
    private readonly AlertStatsService _svc;
    public AlertStatsController(AlertStatsService svc) => _svc = svc;

    [HttpGet("sla")]
    public async Task<IActionResult> Sla([FromQuery] int days = 30) => Ok(await _svc.GetSlaAsync(days));
}
