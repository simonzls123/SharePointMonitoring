using Microsoft.AspNetCore.Mvc;
using Monitoring.Api.Contracts;
using Monitoring.Api.Services;

namespace Monitoring.Api.Controllers;

/// <summary>邮件通知设置（SMTP / 收件人 / 启用开关 / 发送测试）。仅 SystemAdmin。</summary>
[ApiController]
[Route("api/notification")]
public sealed class NotificationController : ApiControllerBase
{
    private readonly NotificationSettingsService _svc;
    public NotificationController(NotificationSettingsService svc) { _svc = svc; }

    /// <summary>读取通知设置（密码掩码、不回显）。</summary>
    [HttpGet("settings")]
    public async Task<IActionResult> Settings()
    {
        if (!IsSystemAdmin) return ForbiddenResult();
        return Ok(await _svc.GetForEditAsync());
    }

    /// <summary>更新通知设置（密码留空=保留原值）。改动即时生效，无需重启。</summary>
    [HttpPut("settings")]
    public async Task<IActionResult> Update([FromBody] NotificationSettingsRequest req)
    {
        if (!IsSystemAdmin) return ForbiddenResult();
        await _svc.UpdateAsync(req, Actor);
        return Ok(new { ok = true });
    }

    /// <summary>发送测试邮件（用当前有效配置，绕过启用开关）。</summary>
    [HttpPost("test")]
    public async Task<IActionResult> Test([FromBody] NotificationTestRequest? req)
    {
        if (!IsSystemAdmin) return ForbiddenResult();
        var (ok, message) = await _svc.SendTestAsync(req?.To, Actor);
        return ok ? Ok(new { ok, message }) : BadRequest(new { ok, message });
    }

    /// <summary>邮件发送记录（倒序，默认 100，最多 500）。</summary>
    [HttpGet("log")]
    public async Task<IActionResult> Log([FromQuery] int take = 100)
    {
        if (!IsSystemAdmin) return ForbiddenResult();
        return Ok(await _svc.GetLogAsync(take));
    }
}
