using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Monitoring.Infrastructure;

namespace Monitoring.Api.Controllers;

/// <summary>CPU/进程异常现场查询；返回当时的进程证据，而不是当前时刻补采的数据。</summary>
[ApiController]
[Route("api/process-forensics")]
public sealed class ProcessForensicsController : ApiControllerBase
{
    private readonly MonitoringDbContext _db;
    public ProcessForensicsController(MonitoringDbContext db) => _db = db;

    [HttpGet]
    public async Task<IActionResult> List(
        [FromQuery] int withinHours = 168, [FromQuery] long? serverId = null,
        [FromQuery] long[]? serverIds = null,
        [FromQuery] string? processName = null, [FromQuery] int take = 200)
    {
        var hours = Math.Clamp(withinHours, 1, 2160);
        take = Math.Clamp(take, 1, 2000);
        var since = DateTime.UtcNow.AddHours(-hours);
        var query = _db.ProcessForensicsSnapshots.AsNoTracking().Where(x => x.CollectTime >= since);
        if (serverIds is { Length: > 0 })
        {
            var ids = serverIds.ToList();
            query = query.Where(x => ids.Contains(x.ServerId));
        }
        else if (serverId.HasValue) query = query.Where(x => x.ServerId == serverId.Value);
        if (!string.IsNullOrWhiteSpace(processName))
            query = query.Where(x => x.PrimaryProcessName != null && x.PrimaryProcessName.Contains(processName));
        var items = await query.OrderByDescending(x => x.CollectTime).Take(take).ToListAsync();
        var names = await _db.ServerNodes.AsNoTracking().ToDictionaryAsync(x => x.Id, x => x.ServerName);
        return Ok(new
        {
            since, until = DateTime.UtcNow, withinHours = hours,
            items = items.Select(x => new
            {
                x.Id, x.CollectTime, x.ServerId,
                serverName = names.GetValueOrDefault(x.ServerId, $"Server-{x.ServerId}"),
                x.HostCpuPercent, x.TriggerReason, x.ProcessCount,
                x.PrimaryProcessId, x.PrimaryProcessName, x.PrimaryCpuPercent,
                x.PrimaryPrivateBytes, x.PrimaryThreadCount, x.PrimaryStartUtc,
                x.PrimaryExecutablePath, x.PrimaryCommandLine, x.PrimaryParentProcessId
            })
        });
    }

    [HttpGet("{id:long}")]
    public async Task<IActionResult> Get(long id)
    {
        var row = await _db.ProcessForensicsSnapshots.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id);
        if (row == null) return NotFound(new { message = "进程异常快照不存在" });
        return Ok(row);
    }
}
