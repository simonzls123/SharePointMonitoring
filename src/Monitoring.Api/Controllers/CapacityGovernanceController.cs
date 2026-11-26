using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Monitoring.Infrastructure;
using Monitoring.Infrastructure.Entities;

namespace Monitoring.Api.Controllers;

/// <summary>发布/配置变更登记与容量异常时间关联。关联只说明时间接近，不宣称因果。</summary>
[ApiController]
[Route("api/capacity")]
public sealed class CapacityGovernanceController : ApiControllerBase
{
    private readonly MonitoringDbContext _db;
    public CapacityGovernanceController(MonitoringDbContext db) => _db = db;

    [HttpGet("changes")]
    public async Task<IActionResult> Changes(
        [FromQuery] int withinDays = 180, [FromQuery] long? environmentId = null, [FromQuery] int take = 500)
    {
        take = Math.Clamp(take, 1, 2000);
        var since = DateTime.UtcNow.AddDays(-Math.Clamp(withinDays, 1, 1095));
        var query = _db.CapacityChangeEvents.AsNoTracking().Where(x => x.OccurredUtc >= since);
        if (environmentId.HasValue) query = query.Where(x => x.EnvironmentId == environmentId.Value);
        var items = await query.OrderByDescending(x => x.OccurredUtc).Take(take).ToListAsync();
        return Ok(new { since, items });
    }

    [HttpPost("changes")]
    public async Task<IActionResult> CreateChange([FromBody] CapacityChangeRequest req)
    {
        if (!IsSystemAdmin) return ForbiddenResult();
        var error = ValidateChange(req);
        if (error != null) return BadRequest(new { message = error });
        var row = ToEntity(req, "Manual");
        _db.CapacityChangeEvents.Add(row);
        await _db.SaveChangesAsync();
        return CreatedAtAction(nameof(Changes), new { id = row.Id }, new { row.Id });
    }

    [HttpPut("changes/{id:long}")]
    public async Task<IActionResult> UpdateChange(long id, [FromBody] CapacityChangeRequest req)
    {
        if (!IsSystemAdmin) return ForbiddenResult();
        var error = ValidateChange(req);
        if (error != null) return BadRequest(new { message = error });
        var row = await _db.CapacityChangeEvents.FirstOrDefaultAsync(x => x.Id == id);
        if (row == null) return NotFound(new { message = "变更记录不存在" });
        row.OccurredUtc = NormalizeUtc(req.OccurredUtc);
        row.ChangeType = NormalizeType(req.ChangeType);
        row.Title = req.Title.Trim();
        row.Description = req.Description;
        row.Owner = Truncate(req.Owner, 100);
        row.ExternalId = Truncate(req.ExternalId, 200);
        row.AffectedServers = Truncate(req.AffectedServers, 500);
        row.EnvironmentId = req.EnvironmentId;
        await _db.SaveChangesAsync();
        return Ok(new { row.Id });
    }

    [HttpDelete("changes/{id:long}")]
    public async Task<IActionResult> DeleteChange(long id)
    {
        if (!IsSystemAdmin) return ForbiddenResult();
        var row = await _db.CapacityChangeEvents.FirstOrDefaultAsync(x => x.Id == id);
        if (row == null) return NotFound(new { message = "变更记录不存在" });
        _db.CapacityChangeEvents.Remove(row);
        await _db.SaveChangesAsync();
        return NoContent();
    }

    [HttpPost("changes/import")]
    public async Task<IActionResult> ImportChanges([FromBody] CapacityChangeImportRequest req)
    {
        if (!IsSystemAdmin) return ForbiddenResult();
        if (string.IsNullOrWhiteSpace(req.Csv))
            return BadRequest(new { message = "csv 不能为空" });
        var lines = req.Csv.Replace("\r\n", "\n").Replace('\r', '\n')
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length < 2)
            return BadRequest(new { message = "CSV 至少需要表头和一行数据" });
        var headers = ParseCsvLine(lines[0])
            .Select((x, i) => (Name: x.Trim(), Index: i))
            .ToDictionary(x => x.Name, x => x.Index, StringComparer.OrdinalIgnoreCase);
        var required = new[] { "occurredUtc", "changeType", "title" };
        var missing = required.Where(x => !headers.ContainsKey(x)).ToList();
        if (missing.Count > 0)
            return BadRequest(new { message = "CSV 缺少列：" + string.Join(", ", missing) });

        var rows = new List<CapacityChangeEvent>();
        var errors = new List<string>();
        foreach (var (line, index) in lines.Skip(1).Select((x, i) => (x, i + 2)).Take(2000))
        {
            var cells = ParseCsvLine(line);
            string Get(string name)
                => headers.TryGetValue(name, out var at) && at < cells.Count ? cells[at].Trim() : string.Empty;
            if (!DateTime.TryParse(Get("occurredUtc"), null,
                    System.Globalization.DateTimeStyles.AssumeUniversal |
                    System.Globalization.DateTimeStyles.AdjustToUniversal, out var occurred))
            {
                errors.Add($"第 {index} 行 occurredUtc 无效");
                continue;
            }
            var title = Get("title");
            if (string.IsNullOrWhiteSpace(title))
            {
                errors.Add($"第 {index} 行 title 为空");
                continue;
            }
            long? environmentId = long.TryParse(Get("environmentId"), out var envId) ? envId : null;
            rows.Add(new CapacityChangeEvent
            {
                OccurredUtc = occurred,
                ChangeType = NormalizeType(Get("changeType")),
                Title = Truncate(title, 200) ?? "untitled",
                Description = Truncate(Get("description"), 8000),
                Owner = Truncate(Get("owner"), 100),
                ExternalId = Truncate(Get("externalId"), 200),
                Source = "Csv",
                AffectedServers = Truncate(Get("affectedServers"), 500),
                EnvironmentId = environmentId
            });
        }
        if (rows.Count > 0)
        {
            _db.CapacityChangeEvents.AddRange(rows);
            await _db.SaveChangesAsync();
        }
        return Ok(new { imported = rows.Count, failed = errors.Count, errors = errors.Take(50) });
    }

    [HttpGet("change-impact")]
    public async Task<IActionResult> ChangeImpact(
        [FromQuery] int withinHours = 720, [FromQuery] long? environmentId = null,
        [FromQuery] long[]? serverIds = null)
    {
        var hours = Math.Clamp(withinHours, 24, 2160);
        var since = DateTime.UtcNow.AddHours(-hours);
        var nodeQuery = _db.ServerNodes.AsNoTracking();
        if (environmentId.HasValue) nodeQuery = nodeQuery.Where(x => x.EnvironmentId == environmentId.Value);
        if (serverIds is { Length: > 0 })
        {
            var ids = serverIds.ToList();
            nodeQuery = nodeQuery.Where(x => ids.Contains(x.Id));
        }
        var nodeIds = await nodeQuery.Select(x => x.Id).ToListAsync();
        var capacity = await _db.CapacityHourlies.AsNoTracking()
            .Where(x => x.BucketStart >= since && nodeIds.Contains(x.ServerId))
            .ToListAsync();
        var changesQuery = _db.CapacityChangeEvents.AsNoTracking().Where(x => x.OccurredUtc >= since.AddDays(-1));
        if (environmentId.HasValue)
            changesQuery = changesQuery.Where(x => x.EnvironmentId == null || x.EnvironmentId == environmentId.Value);
        var changes = await changesQuery.OrderByDescending(x => x.OccurredUtc).Take(1000).ToListAsync();

        var buckets = capacity.GroupBy(x => x.BucketStart).OrderBy(x => x.Key).Select(g => new
        {
            bucketStart = g.Key,
            peakUsers = g.Sum(x => (long)x.PeakActiveUsers5m),
            peakRps = g.Sum(x => x.PeakRps),
            p95Ms = g.Max(x => x.P95Ms),
            p99Ms = g.Max(x => x.P99Ms),
            errors5xx = g.Sum(x => x.Error5xxCount),
            status503 = g.Sum(x => x.Status503Count)
        }).ToList();
        if (buckets.Count < 6)
            return Ok(new
            {
                since, until = DateTime.UtcNow, hasEnoughData = false,
                reason = "小时容量数据少于 6 个桶，暂不能识别异常峰值", buckets, changes, anomalies = Array.Empty<object>()
            });

        var orderedP95 = buckets.Select(x => (double)x.p95Ms).OrderBy(x => x).ToList();
        var medianP95 = orderedP95[orderedP95.Count / 2];
        var orderedRps = buckets.Select(x => (double)x.peakRps).OrderBy(x => x).ToList();
        var p90Rps = orderedRps[Math.Clamp((int)Math.Ceiling(orderedRps.Count * 0.9) - 1, 0, orderedRps.Count - 1)];
        var anomalies = buckets
            .Where(x => (medianP95 > 0 && x.p95Ms >= medianP95 * 1.5) || (double)x.peakRps >= p90Rps)
            .OrderByDescending(x => x.bucketStart)
            .Take(30)
            .Select(x =>
            {
                var nearest = changes
                    .Select(c => new { change = c, minutes = Math.Abs((c.OccurredUtc - x.bucketStart).TotalMinutes) })
                    .Where(c => c.minutes <= 360)
                    .OrderBy(c => c.minutes)
                    .FirstOrDefault();
                var previous = buckets.Where(b => b.bucketStart < x.bucketStart)
                    .OrderByDescending(b => b.bucketStart).Take(6).ToList();
                var baselineRps = previous.Count == 0 ? 0 : previous.Average(b => (double)b.peakRps);
                return new
                {
                    x.bucketStart, x.peakUsers, x.peakRps, x.p95Ms, x.p99Ms, x.errors5xx, x.status503,
                    rpsDeltaPercent = baselineRps <= 0 ? (double?)null
                        : Math.Round(((double)x.peakRps - baselineRps) * 100 / baselineRps, 1),
                    nearestChange = nearest?.change,
                    minutesFromChange = nearest == null ? (double?)null : Math.Round(nearest.minutes, 0),
                    association = nearest == null
                        ? "未找到 6 小时内变更"
                        : "时间接近，需结合发布内容和资源曲线判断，不能直接认定因果"
                };
            }).ToList();
        return Ok(new
        {
            since, until = DateTime.UtcNow, hasEnoughData = true,
            method = "P95 高于窗口中位数 1.5 倍或 RPS 进入窗口前 10% 视为异常；关联最近 6 小时变更",
            buckets, changes, anomalies
        });
    }

    private static CapacityChangeEvent ToEntity(CapacityChangeRequest req, string source) => new()
    {
        OccurredUtc = NormalizeUtc(req.OccurredUtc),
        ChangeType = NormalizeType(req.ChangeType),
        Title = req.Title.Trim(),
        Description = req.Description,
        Owner = Truncate(req.Owner, 100),
        ExternalId = Truncate(req.ExternalId, 200),
        Source = source,
        AffectedServers = Truncate(req.AffectedServers, 500),
        EnvironmentId = req.EnvironmentId
    };

    private static string? ValidateChange(CapacityChangeRequest req)
    {
        if (req.OccurredUtc == default) return "occurredUtc 不能为空";
        if (string.IsNullOrWhiteSpace(req.Title) || req.Title.Length > 200)
            return "title 不能为空且不能超过 200 字符";
        return null;
    }

    private static string NormalizeType(string? value)
    {
        var v = string.IsNullOrWhiteSpace(value) ? "Config" : value.Trim();
        var allowed = new[] { "Release", "Config", "Patch", "Backup", "Infrastructure", "Other" };
        return allowed.FirstOrDefault(x => string.Equals(x, v, StringComparison.OrdinalIgnoreCase)) ?? "Other";
    }

    private static DateTime NormalizeUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
    };

    private static string? Truncate(string? value, int max)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim().Length <= max ? value.Trim() : value.Trim()[..max];

    private static List<string> ParseCsvLine(string line)
    {
        var result = new List<string>();
        var current = new System.Text.StringBuilder();
        var quoted = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (c == '"')
            {
                if (quoted && i + 1 < line.Length && line[i + 1] == '"') { current.Append('"'); i++; }
                else quoted = !quoted;
            }
            else if (c == ',' && !quoted) { result.Add(current.ToString()); current.Clear(); }
            else current.Append(c);
        }
        result.Add(current.ToString());
        return result;
    }
}

public sealed record CapacityChangeRequest(
    DateTime OccurredUtc, string ChangeType, string Title,
    string? Description = null, string? Owner = null, string? ExternalId = null,
    string? AffectedServers = null, long? EnvironmentId = null);

public sealed record CapacityChangeImportRequest(string Csv);
