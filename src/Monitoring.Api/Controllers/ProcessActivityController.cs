using System.Data;
using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Monitoring.Infrastructure;
using Monitoring.Infrastructure.Entities;

namespace Monitoring.Api.Controllers;

public sealed record ProcessActivityCaptureRequest(long ServerId, int ProcessId, string StartUtcTicks, string Mode = "Auto");

[ApiController, Route("api/process-activity")]
public sealed class ProcessActivityController(MonitoringDbContext db, IConfiguration configuration) : ApiControllerBase
{
    // The Center runs without a Windows authentication prompt. Request permission is
    // fail-closed and must be granted explicitly to the X-User value or X-Role value.
    private bool CanRequest =>
        !string.Equals(Actor, "anonymous", StringComparison.OrdinalIgnoreCase) &&
        ((configuration.GetSection("Monitoring:ProcessActivity:Operators").Get<string[]>() ?? [])
            .Any(x => string.Equals(x, Actor, StringComparison.OrdinalIgnoreCase)) ||
         (configuration.GetSection("Monitoring:ProcessActivity:OperatorGroups").Get<string[]>() ?? [])
            .Any(x => string.Equals(x, Role, StringComparison.OrdinalIgnoreCase)));

    [HttpGet("latest")]
    public async Task<IActionResult> Latest(long serverId, CancellationToken ct)
    {
        var row = await db.ProcessActivityLatest.AsNoTracking().SingleOrDefaultAsync(x => x.ServerId == serverId, ct);
        var now = DateTime.UtcNow;
        return Ok(new { nowUtc = now, canRequest = CanRequest, serverId,
            observedUtc = row?.ObservedUtc, receivedUtc = row?.ReceivedUtc,
            stale = row == null || row.ObservedUtc < now.AddSeconds(-20) || row.ObservedUtc > now.AddSeconds(10),
            snapshot = row == null ? (JsonElement?)null : Parse(row.Payload) });
    }

    [HttpGet("history")]
    public async Task<IActionResult> History(long serverId, int processId, string startUtcTicks, int minutes = 60, CancellationToken ct = default)
    {
        if (!long.TryParse(startUtcTicks, out var ticks) || ticks <= 0) return BadRequest(new { message = "进程启动时间无效" });
        var since = DateTime.UtcNow.AddMinutes(-Math.Clamp(minutes, 1, 240));
        var rows = await db.ProcessActivityHistory.AsNoTracking().Where(x => x.ServerId == serverId && x.BucketUtc >= since)
            .OrderBy(x => x.BucketUtc).Take(240).ToListAsync(ct);
        return Ok(rows.Select(x => new { observedUtc = x.ObservedUtc, process = FindProcess(x.Payload, processId, ticks) }));
    }

    [HttpGet("results")]
    public async Task<IActionResult> Results(long serverId, int page = 1, int pageSize = 20, CancellationToken ct = default)
    {
        page = Math.Clamp(page, 1, 10000); pageSize = Math.Clamp(pageSize, 1, 100);
        var query = db.ProcessActivityResults.AsNoTracking().Where(x => x.ServerId == serverId);
        var total = await query.CountAsync(ct);
        var items = await query.OrderByDescending(x => x.StartedUtc).Skip((page - 1) * pageSize).Take(pageSize)
            .Select(x => new { x.SessionId, x.ProcessId, startUtcTicks = x.StartUtcTicks.ToString(), x.Mode,
                x.StartedUtc, x.CompletedUtc, x.Status, x.RequestId }).ToListAsync(ct);
        return Ok(new { total, page, pageSize, items });
    }

    [HttpGet("results/{id:guid}")]
    public async Task<IActionResult> Result(Guid id, CancellationToken ct)
    {
        var row = await db.ProcessActivityResults.AsNoTracking().SingleOrDefaultAsync(x => x.SessionId == id, ct);
        return row == null ? NotFound() : Ok(Parse(row.Payload));
    }

    [HttpGet("requests")]
    public async Task<IActionResult> Requests(long serverId, CancellationToken ct)
    {
        var since = DateTime.UtcNow.AddHours(-1);
        var now = DateTime.UtcNow;
        var rows = await db.ProcessActivityRequests.AsNoTracking().Where(x => x.ServerId == serverId && x.CreatedUtc >= since)
            .OrderByDescending(x => x.CreatedUtc).Take(20).ToListAsync(ct);
        return Ok(rows.Select(x => new { x.Id, x.ProcessId, x.Mode, x.CreatedUtc, x.SessionId,
            status = (x.Status == "Queued" && x.ExpiresUtc < now || x.Status == "Running" && x.ClaimedUtc < now.AddSeconds(-90)) ? "Expired" : x.Status }));
    }

    [HttpPost("requests")]
    public async Task<IActionResult> RequestCapture(ProcessActivityCaptureRequest request, CancellationToken ct)
    {
        if (!CanRequest) return ForbiddenResult("短时诊断需要中心配置的 Windows 操作账号或组权限");
        if (request.ProcessId <= 4 || !long.TryParse(request.StartUtcTicks, out var ticks) || ticks <= 0 ||
            request.Mode is not ("Cpu" or "Memory" or "Auto")) return BadRequest(new { message = "进程身份或采样类型无效" });
        var requestId = Guid.NewGuid();
        // Production enables SQL retry-on-failure. Retry the transaction as one unit,
        // retaining its ID so an unknown commit outcome cannot enqueue a second capture.
        return await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
        db.ChangeTracker.Clear();
        var now = DateTime.UtcNow;
        var committed = await db.ProcessActivityRequests.AsNoTracking().SingleOrDefaultAsync(x => x.Id == requestId, ct);
        if (committed != null) return (IActionResult)Accepted(new { committed.Id, committed.Status, committed.ExpiresUtc });
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var latest = await db.ProcessActivityLatest.AsNoTracking().SingleOrDefaultAsync(x => x.ServerId == request.ServerId, ct);
        if (latest == null || latest.ObservedUtc < now.AddSeconds(-20) || latest.ObservedUtc > now.AddSeconds(10) ||
            FindProcess(latest.Payload, request.ProcessId, ticks) == null)
            return Conflict(new { message = "进程快照已过期或身份变化，请等待新采样后重试" });
        if (await db.ProcessActivityRequests.AnyAsync(x => x.ServerId == request.ServerId &&
            (x.Status == "Queued" && x.ExpiresUtc > now || x.Status == "Running" && x.ClaimedUtc > now.AddSeconds(-90)), ct))
            return Conflict(new { message = "该服务器已有待处理诊断，请等待完成" });
        if (await db.ProcessActivityRequests.CountAsync(x => x.ServerId == request.ServerId && x.CreatedUtc > now.AddMinutes(-1), ct) >= 6)
            return StatusCode(429, new { message = "诊断请求过于频繁，请稍后再试" });
        var item = new ProcessActivityRequest { Id = requestId, ServerId = request.ServerId,
            ProcessId = request.ProcessId, StartUtcTicks = ticks, Mode = request.Mode,
            CreatedUtc = now, ExpiresUtc = now.AddMinutes(2), RequestedBy = Actor };
        db.ProcessActivityRequests.Add(item);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return Accepted(new { item.Id, item.Status, item.ExpiresUtc });
        });
    }

    private static JsonElement Parse(string json)
    { using var doc = JsonDocument.Parse(json); return doc.RootElement.Clone(); }
    private static JsonElement? FindProcess(string json, int pid, long ticks)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) return null;
        foreach (var item in items.EnumerateArray())
            if (item.TryGetProperty("processId", out var id) && id.TryGetInt32(out var value) && value == pid &&
                item.TryGetProperty("startUtcTicks", out var start) &&
                long.TryParse(start.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var actual) && actual == ticks)
                return item.Clone();
        return null;
    }
}
