using Microsoft.AspNetCore.Mvc;
using Monitoring.Api.Services;

namespace Monitoring.Api.Controllers;

/// <summary>报表中心（设计文档 14）。</summary>
[ApiController]
[Route("api/reports")]
public sealed class ReportController : ApiControllerBase
{
    private readonly ReportService _svc;
    private readonly CapacityReportService _capacity;
    private readonly ReportExportService _export;
    public ReportController(ReportService svc, CapacityReportService capacity, ReportExportService export)
    {
        _svc = svc;
        _capacity = capacity;
        _export = export;
    }

    [HttpGet("daily")]
    public async Task<IActionResult> Daily([FromQuery] DateTime? date)
        => Ok(await _svc.GetDailyAsync((date ?? DateTime.UtcNow).Date));

    [HttpGet("weekly")]
    public async Task<IActionResult> Weekly([FromQuery] DateTime? end)
        => Ok(await _svc.GetWeeklyAsync((end ?? DateTime.UtcNow).Date));

    [HttpGet("monthly")]
    public async Task<IActionResult> Monthly([FromQuery] DateTime? end)
        => Ok(await _svc.GetMonthlyAsync((end ?? DateTime.UtcNow).Date));

    [HttpGet("site-split")]
    public async Task<IActionResult> SiteSplit() => Ok(await _svc.GetSiteSplitReportAsync());

    /// <summary>
    /// 容量月报/季报。format=json 返回结构化数据与报告模型；md/pdf/xlsx 返回同一模型导出。
    /// </summary>
    [HttpGet("capacity")]
    public async Task<IActionResult> Capacity(
        [FromQuery] DateTime? end = null,
        [FromQuery] string period = "month",
        [FromQuery] int currentUsers = 20000,
        [FromQuery] int additionalUsers = 5000,
        [FromQuery] string targetMode = "additional",
        [FromQuery] string userBasis = "registered",
        [FromQuery] double safetyMargin = 1.2,
        [FromQuery] long? environmentId = null,
        [FromQuery] long[]? serverIds = null,
        [FromQuery] string format = "json")
    {
        if (currentUsers <= 0 || additionalUsers <= 0)
            return BadRequest(new { message = "currentUsers 和 additionalUsers 必须大于 0" });
        var result = await _capacity.BuildAsync(
            end ?? DateTime.UtcNow, period, currentUsers, additionalUsers, targetMode,
            userBasis, Math.Clamp(safetyMargin, 1d, 2d), environmentId, serverIds);
        if (string.Equals(format, "json", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(format))
            return Ok(new { data = result.Data, document = result.Document });
        try
        {
            var periodLabel = string.Equals(period, "quarter", StringComparison.OrdinalIgnoreCase) ? "quarter" : "month";
            var (content, contentType, fileName) = _export.Export(
                result.Document, format, $"capacity-{periodLabel}-{DateTime.UtcNow:yyyyMMdd}");
            return File(content, contentType, fileName);
        }
        catch (ArgumentException ex) { return BadRequest(new { message = ex.Message }); }
        catch (InvalidOperationException ex) { return StatusCode(503, new { message = ex.Message }); }
    }
}
