using Microsoft.EntityFrameworkCore;
using Monitoring.Domain.Availability;
using Monitoring.Infrastructure;
using Monitoring.Infrastructure.Entities;

namespace Monitoring.Worker.Jobs;

/// <summary>按目标间隔执行只读外部合成事务探针，并把分层耗时写入中心库。</summary>
public sealed class AvailabilityProbeJob
{
    public async Task<int> RunAsync(
        MonitoringDbContext db, DateTime nowUtc, CancellationToken ct = default, int maxTargets = 20)
    {
        var targets = await db.AvailabilityProbeTargets.AsNoTracking()
            .Where(x => x.Enabled)
            .OrderBy(x => x.UpdatedUtc)
            .Take(Math.Clamp(maxTargets, 1, 100))
            .ToListAsync(ct);
        if (targets.Count == 0) return 0;

        var ids = targets.Select(x => x.Id).ToList();
        var latest = await db.AvailabilityProbeResults.AsNoTracking()
            .Where(x => ids.Contains(x.TargetId))
            .GroupBy(x => x.TargetId)
            .Select(g => new { TargetId = g.Key, LastStartedUtc = g.Max(x => x.StartedUtc) })
            .ToDictionaryAsync(x => x.TargetId, x => x.LastStartedUtc, ct);
        var runner = new AvailabilityProbeRunner();
        var added = 0;
        foreach (var target in targets)
        {
            ct.ThrowIfCancellationRequested();
            if (latest.TryGetValue(target.Id, out var last) &&
                nowUtc - last < TimeSpan.FromMinutes(Math.Max(1, target.IntervalMinutes)))
                continue;
            var outcome = await runner.RunAsync(new AvailabilityProbeSpec(
                target.Url, target.ProbeKind, target.ExpectedStatusMin,
                target.ExpectedStatusMax, target.TimeoutSeconds), ct);
            db.AvailabilityProbeResults.Add(new AvailabilityProbeResult
            {
                TargetId = target.Id,
                StartedUtc = outcome.StartedUtc,
                CompletedUtc = outcome.CompletedUtc,
                Success = outcome.Success,
                StatusCode = outcome.StatusCode,
                DnsMs = outcome.DnsMs,
                ConnectMs = outcome.ConnectMs,
                TlsMs = outcome.TlsMs,
                TtfbMs = outcome.TtfbMs,
                DownloadMs = outcome.DownloadMs,
                TotalMs = outcome.TotalMs,
                BytesRead = outcome.BytesRead,
                ErrorCode = outcome.ErrorCode,
                ErrorMessage = outcome.ErrorMessage,
                ServerHeader = outcome.ServerHeader
            });
            added++;
        }
        if (added > 0) await db.SaveChangesAsync(ct);
        return added;
    }
}
