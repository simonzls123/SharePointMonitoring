using Microsoft.EntityFrameworkCore;
using Monitoring.Infrastructure;

namespace Monitoring.Api.Services;

/// <summary>
/// Binds a load-test window to the WFE and SQL resource samples collected at the same time.
/// The value is the highest per-node P95, so a quiet node cannot hide a hot node.
/// </summary>
public static class LoadTestResourceCorrelator
{
    public sealed record Result(decimal? WfeCpuP95, decimal? SqlCpuP95);

    public static async Task<Result> CorrelateAsync(
        MonitoringDbContext db,
        DateTime startedUtc,
        DateTime finishedUtc,
        CancellationToken cancellationToken = default)
    {
        var start = NormalizeUtc(startedUtc).AddSeconds(-30);
        var end = NormalizeUtc(finishedUtc).AddSeconds(30);
        if (end < start) (start, end) = (end, start);

        var wfeNodeIds = await db.ServerNodes.AsNoTracking()
            .Where(x => x.ServerRole == "WFE" || x.ServerRole == "APP")
            .Select(x => x.Id)
            .ToListAsync(cancellationToken);

        var wfeCpuP95 = (decimal?)null;
        if (wfeNodeIds.Count > 0)
        {
            var samples = await db.ServerPerfs.AsNoTracking()
                .Where(x => wfeNodeIds.Contains(x.ServerId) &&
                            x.CollectTime >= start && x.CollectTime <= end)
                .Select(x => new { x.ServerId, x.CpuPercent })
                .ToListAsync(cancellationToken);

            wfeCpuP95 = HighestNodeP95(samples.Select(x => (x.ServerId, (decimal?)x.CpuPercent)));
        }

        var sqlNodeIds = await db.ServerNodes.AsNoTracking()
            .Where(x => x.ServerRole == "SQL")
            .Select(x => x.Id)
            .ToListAsync(cancellationToken);

        var sqlCpuP95 = (decimal?)null;
        if (sqlNodeIds.Count > 0)
        {
            var samples = await db.SqlPerfs.AsNoTracking()
                .Where(x => sqlNodeIds.Contains(x.SqlServerId) &&
                            x.CollectTime >= start && x.CollectTime <= end &&
                            x.CpuPercent != null)
                .Select(x => new { x.SqlServerId, x.CpuPercent })
                .ToListAsync(cancellationToken);

            sqlCpuP95 = HighestNodeP95(samples.Select(x => (x.SqlServerId, x.CpuPercent)));
        }

        return new Result(wfeCpuP95, sqlCpuP95);
    }

    internal static decimal? HighestNodeP95(IEnumerable<(long NodeId, decimal? Value)> samples)
    {
        var perNode = samples
            .Where(x => x.Value.HasValue)
            .GroupBy(x => x.NodeId)
            .Select(group => Percentile95(group.Select(x => x.Value!.Value).ToArray()))
            .Where(x => x.HasValue)
            .Select(x => x!.Value)
            .ToArray();
        return perNode.Length == 0 ? null : perNode.Max();
    }

    internal static decimal? Percentile95(IReadOnlyList<decimal> values)
    {
        if (values.Count == 0) return null;
        var sorted = values.OrderBy(x => x).ToArray();
        var rank = (int)Math.Ceiling(sorted.Length * 0.95);
        if (rank < 1) rank = 1;
        if (rank > sorted.Length) rank = sorted.Length;
        return Math.Round(sorted[rank - 1], 2);
    }

    private static DateTime NormalizeUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
    };
}
