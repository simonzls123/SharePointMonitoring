using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Monitoring.Domain.Availability;
using Monitoring.Infrastructure;
using Monitoring.Infrastructure.Entities;

namespace Monitoring.Api.Controllers;

/// <summary>外部合成事务探针和真实浏览器延迟观测。</summary>
[ApiController]
[Route("api/availability")]
public sealed class AvailabilityController : ApiControllerBase
{
    private readonly MonitoringDbContext _db;
    private readonly AvailabilityProbeRunner _runner;
    public AvailabilityController(MonitoringDbContext db, AvailabilityProbeRunner runner)
    {
        _db = db;
        _runner = runner;
    }

    [HttpGet("targets")]
    public async Task<IActionResult> Targets()
    {
        var items = await _db.AvailabilityProbeTargets.AsNoTracking()
            .OrderByDescending(x => x.Enabled).ThenBy(x => x.Name).ToListAsync();
        return Ok(new { items });
    }

    [HttpPost("targets")]
    public async Task<IActionResult> CreateTarget([FromBody] ProbeTargetRequest req)
    {
        if (!IsSystemAdmin) return ForbiddenResult();
        var error = Validate(req);
        if (error != null) return BadRequest(new { message = error });
        var target = new AvailabilityProbeTarget
        {
            Name = req.Name.Trim(), Url = req.Url.Trim(), ProbeKind = NormalizeKind(req.ProbeKind),
            ExpectedStatusMin = req.ExpectedStatusMin, ExpectedStatusMax = req.ExpectedStatusMax,
            TimeoutSeconds = Math.Clamp(req.TimeoutSeconds, 1, 120),
            IntervalMinutes = Math.Clamp(req.IntervalMinutes, 1, 1440),
            Enabled = req.Enabled, Notes = Truncate(req.Notes, 500)
        };
        _db.AvailabilityProbeTargets.Add(target);
        await _db.SaveChangesAsync();
        return CreatedAtAction(nameof(Targets), new { id = target.Id }, new { target.Id });
    }

    [HttpPut("targets/{id:long}")]
    public async Task<IActionResult> UpdateTarget(long id, [FromBody] ProbeTargetRequest req)
    {
        if (!IsSystemAdmin) return ForbiddenResult();
        var error = Validate(req);
        if (error != null) return BadRequest(new { message = error });
        var target = await _db.AvailabilityProbeTargets.FirstOrDefaultAsync(x => x.Id == id);
        if (target == null) return NotFound(new { message = "探针目标不存在" });
        target.Name = req.Name.Trim();
        target.Url = req.Url.Trim();
        target.ProbeKind = NormalizeKind(req.ProbeKind);
        target.ExpectedStatusMin = req.ExpectedStatusMin;
        target.ExpectedStatusMax = req.ExpectedStatusMax;
        target.TimeoutSeconds = Math.Clamp(req.TimeoutSeconds, 1, 120);
        target.IntervalMinutes = Math.Clamp(req.IntervalMinutes, 1, 1440);
        target.Enabled = req.Enabled;
        target.Notes = Truncate(req.Notes, 500);
        target.UpdatedUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        return Ok(new { target.Id, target.UpdatedUtc });
    }

    [HttpDelete("targets/{id:long}")]
    public async Task<IActionResult> DeleteTarget(long id)
    {
        if (!IsSystemAdmin) return ForbiddenResult();
        var target = await _db.AvailabilityProbeTargets.FirstOrDefaultAsync(x => x.Id == id);
        if (target == null) return NotFound(new { message = "探针目标不存在" });
        // Keep observations for audit only when another target cannot own them; delete together
        // to avoid orphan rows that the UI can no longer explain.
        var results = await _db.AvailabilityProbeResults.Where(x => x.TargetId == id).ToListAsync();
        if (results.Count > 0) _db.AvailabilityProbeResults.RemoveRange(results);
        _db.AvailabilityProbeTargets.Remove(target);
        await _db.SaveChangesAsync();
        return NoContent();
    }

    [HttpPost("targets/{id:long}/run")]
    public async Task<IActionResult> RunTarget(long id, CancellationToken ct)
    {
        if (!IsSystemAdmin) return ForbiddenResult();
        var target = await _db.AvailabilityProbeTargets.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (target == null) return NotFound(new { message = "探针目标不存在" });
        var outcome = await _runner.RunAsync(new AvailabilityProbeSpec(
            target.Url, target.ProbeKind, target.ExpectedStatusMin, target.ExpectedStatusMax,
            target.TimeoutSeconds), ct);
        var result = ToResult(target.Id, outcome);
        _db.AvailabilityProbeResults.Add(result);
        await _db.SaveChangesAsync(ct);
        return Ok(new { result.Id, result.Success, result.StatusCode, result.TtfbMs, result.TotalMs, result.ErrorMessage });
    }

    [HttpGet("results")]
    public async Task<IActionResult> Results(
        [FromQuery] int withinHours = 24, [FromQuery] long? targetId = null, [FromQuery] int take = 500)
    {
        var hours = Math.Clamp(withinHours, 1, 2160);
        take = Math.Clamp(take, 1, 2000);
        var since = DateTime.UtcNow.AddHours(-hours);
        var query = _db.AvailabilityProbeResults.AsNoTracking().Where(x => x.StartedUtc >= since);
        if (targetId.HasValue) query = query.Where(x => x.TargetId == targetId.Value);
        var results = await query.OrderByDescending(x => x.StartedUtc).Take(take).ToListAsync();
        var targets = await _db.AvailabilityProbeTargets.AsNoTracking().ToDictionaryAsync(x => x.Id);
        var items = results.Select(x => new
        {
            x.Id, x.TargetId,
            targetName = targets.GetValueOrDefault(x.TargetId)?.Name ?? $"Target-{x.TargetId}",
            targetUrl = targets.GetValueOrDefault(x.TargetId)?.Url,
            x.StartedUtc, x.CompletedUtc, x.Success, x.StatusCode,
            x.DnsMs, x.ConnectMs, x.TlsMs, x.TtfbMs, x.DownloadMs, x.TotalMs,
            x.BytesRead, x.ErrorCode, x.ErrorMessage, x.ServerHeader
        }).ToList();

        var summary = results.GroupBy(x => x.TargetId).Select(g =>
        {
            var ordered = g.OrderBy(x => x.StartedUtc).ToList();
            var ttfb = ordered.Where(x => x.TtfbMs.HasValue).Select(x => x.TtfbMs!.Value).OrderBy(x => x).ToList();
            return new
            {
                targetId = g.Key,
                targetName = targets.GetValueOrDefault(g.Key)?.Name ?? $"Target-{g.Key}",
                checks = ordered.Count,
                failures = ordered.Count(x => !x.Success),
                successRate = ordered.Count == 0 ? 0 : Math.Round(ordered.Count(x => x.Success) * 100d / ordered.Count, 2),
                p95TtfbMs = Percentile(ttfb, 0.95),
                avgTotalMs = ordered.Count == 0 ? 0 : Math.Round(ordered.Average(x => x.TotalMs), 1),
                lastCheckedUtc = ordered.LastOrDefault()?.StartedUtc,
                lastSuccess = ordered.LastOrDefault()?.Success
            };
        }).ToList();
        return Ok(new { since, until = DateTime.UtcNow, withinHours = hours, summary, items });
    }

    [HttpPost("client-timings")]
    public async Task<IActionResult> RecordClientTiming([FromBody] ClientTimingRequest req)
    {
        if (!Uri.TryCreate(req.TargetUrl, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https"))
            return BadRequest(new { message = "targetUrl 必须是 http/https 绝对地址" });
        if (req.TtfbMs is < 0 or > 600000 || req.LoadMs is < 0 or > 600000 ||
            req.StableMs is < 0 or > 600000)
            return BadRequest(new { message = "延迟字段必须为 0-600000 毫秒" });
        var row = new ClientLatencyObservation
        {
            TargetUrl = req.TargetUrl.Trim(),
            PageName = Truncate(req.PageName, 200),
            RecordedAtUtc = NormalizeUtc(req.RecordedAtUtc ?? DateTime.UtcNow),
            Browser = Truncate(req.Browser, 100),
            DeviceType = Truncate(req.DeviceType, 50),
            DnsMs = ClampNullable(req.DnsMs),
            TtfbMs = ClampNullable(req.TtfbMs),
            DownloadMs = ClampNullable(req.DownloadMs),
            DomContentLoadedMs = ClampNullable(req.DomContentLoadedMs),
            LoadMs = ClampNullable(req.LoadMs),
            StableMs = ClampNullable(req.StableMs),
            StatusCode = req.StatusCode is >= 100 and <= 599 ? req.StatusCode : null,
            Success = req.Success,
            ClientUser = Truncate(req.ClientUser, 100),
            UserAgent = Truncate(req.UserAgent, 1000),
            ErrorMessage = Truncate(req.ErrorMessage, 2000)
        };
        _db.ClientLatencyObservations.Add(row);
        await _db.SaveChangesAsync();
        return Ok(new { row.Id, row.RecordedAtUtc });
    }

    [HttpGet("client-timings")]
    public async Task<IActionResult> ClientTimings([FromQuery] int withinHours = 24, [FromQuery] int take = 500)
    {
        var hours = Math.Clamp(withinHours, 1, 2160);
        take = Math.Clamp(take, 1, 2000);
        var since = DateTime.UtcNow.AddHours(-hours);
        var items = await _db.ClientLatencyObservations.AsNoTracking()
            .Where(x => x.RecordedAtUtc >= since)
            .OrderByDescending(x => x.RecordedAtUtc).Take(take).ToListAsync();
        return Ok(new { since, until = DateTime.UtcNow, withinHours = hours, items });
    }

    private static AvailabilityProbeResult ToResult(long targetId, AvailabilityProbeOutcome x) => new()
    {
        TargetId = targetId, StartedUtc = x.StartedUtc, CompletedUtc = x.CompletedUtc,
        Success = x.Success, StatusCode = x.StatusCode, DnsMs = x.DnsMs, ConnectMs = x.ConnectMs,
        TlsMs = x.TlsMs, TtfbMs = x.TtfbMs, DownloadMs = x.DownloadMs, TotalMs = x.TotalMs,
        BytesRead = x.BytesRead, ErrorCode = x.ErrorCode, ErrorMessage = x.ErrorMessage,
        ServerHeader = x.ServerHeader
    };

    private static string? Validate(ProbeTargetRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.Name) || req.Name.Length > 200)
            return "name 不能为空且不能超过 200 字符";
        if (!Uri.TryCreate(req.Url, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(uri.UserInfo))
            return "url 必须是 http/https 绝对地址，且不能包含凭据";
        if (req.ExpectedStatusMin is < 100 or > 599 || req.ExpectedStatusMax is < 100 or > 599 ||
            req.ExpectedStatusMin > req.ExpectedStatusMax)
            return "期望状态码范围无效";
        return null;
    }

    private static string NormalizeKind(string? value)
    {
        var normalized = string.IsNullOrWhiteSpace(value) ? "Page" : value.Trim();
        var allowed = new[] { "Login", "Home", "Page", "List", "Document", "Api" };
        return allowed.FirstOrDefault(x => string.Equals(x, normalized, StringComparison.OrdinalIgnoreCase)) ?? "Page";
    }

    private static int? Percentile(IReadOnlyList<int> values, double percentile)
    {
        if (values.Count == 0) return null;
        var rank = (int)Math.Ceiling(values.Count * percentile);
        return values[Math.Clamp(rank - 1, 0, values.Count - 1)];
    }

    private static int? ClampNullable(int? value)
        => value.HasValue ? Math.Clamp(value.Value, 0, 600000) : null;

    private static DateTime NormalizeUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
    };

    private static string? Truncate(string? value, int max)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim().Length <= max ? value.Trim() : value.Trim()[..max];
}

public sealed record ProbeTargetRequest(
    string Name, string Url, string? ProbeKind = "Page",
    int ExpectedStatusMin = 200, int ExpectedStatusMax = 399,
    int TimeoutSeconds = 20, int IntervalMinutes = 5, bool Enabled = true, string? Notes = null);

public sealed record ClientTimingRequest(
    string TargetUrl, string? PageName = null, DateTime? RecordedAtUtc = null,
    string? Browser = null, string? DeviceType = null,
    int? DnsMs = null, int? TtfbMs = null, int? DownloadMs = null,
    int? DomContentLoadedMs = null, int? LoadMs = null, int? StableMs = null,
    int? StatusCode = null, bool Success = true, string? ClientUser = null,
    string? UserAgent = null, string? ErrorMessage = null);
