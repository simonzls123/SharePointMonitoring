using Archive.Core.Abstractions;
using Microsoft.EntityFrameworkCore;
using Monitoring.Api.Contracts;
using Monitoring.Infrastructure;
using Monitoring.Infrastructure.Entities;

namespace Monitoring.Api.Services;

/// <summary>
/// Stores an OM-derived platform-health snapshot. The Worker prefers this snapshot over
/// log-text heuristics; a missing count remains NULL instead of becoming a green zero.
/// </summary>
public sealed class PlatformHealthService
{
    private readonly MonitoringDbContext _db;
    private readonly IClock _clock;

    public PlatformHealthService(MonitoringDbContext db, IClock clock)
    {
        _db = db;
        _clock = clock;
    }

    public async Task<object> ApplyAsync(
        PlatformHealthRequest req,
        long environmentId,
        string tokenAgentId,
        CancellationToken ct = default)
    {
        var agentId = string.IsNullOrWhiteSpace(req.AgentId) ? tokenAgentId : req.AgentId.Trim();
        var machineName = req.MachineName?.Trim();
        if (string.IsNullOrWhiteSpace(machineName))
            throw new ArgumentException("machineName 不能为空");

        var collectedAt = NormalizeUtc(req.CollectedAtUtc ?? _clock.UtcNow);
        var candidates = await _db.ServerNodes.Where(
            x => x.EnvironmentId == environmentId &&
                 (x.AgentId == agentId || x.MachineName == machineName || x.ServerName == machineName))
            .ToListAsync(ct);
        // Prefer the actual WFE/app node over an ARCHIVE/collector registration
        // that happens to share the same machine name.
        var node = candidates
            .OrderByDescending(x => x.ServerRole == "WFE" || x.ServerRole == "APP")
            .ThenByDescending(x => x.AgentRole != "ARCHIVE")
            .FirstOrDefault();

        var row = await _db.SharePointHealthSnapshots.FirstOrDefaultAsync(
            x => x.CollectorId == agentId && x.CollectedAtUtc == collectedAt, ct);
        if (row == null)
        {
            row = new SharePointHealthSnapshot
            {
                CollectorId = agentId.Length <= 100 ? agentId : agentId[..100],
                CollectedAtUtc = collectedAt
            };
            _db.SharePointHealthSnapshots.Add(row);
        }

        row.MachineName = Truncate(machineName, 200) ?? "unknown";
        row.FarmId = Truncate(req.FarmId, 100);
        row.ServerNodeId = node?.Id;
        row.HealthAnalyzerCriticalCount = req.HealthAnalyzerCriticalCount;
        row.HealthAnalyzerWarningCount = req.HealthAnalyzerWarningCount;
        row.HealthAnalyzerSuccessCount = req.HealthAnalyzerSuccessCount;
        row.TimerJobFailureCount = req.TimerJobFailureCount;
        row.TimerJobSucceededCount = req.TimerJobSucceededCount;
        row.TimerJobHistoryCount = req.TimerJobHistoryCount;
        row.WfeServiceHealthy = req.WfeServiceHealthy;
        row.SearchServiceHealthy = req.SearchServiceHealthy;
        row.DistributedCacheHealthy = req.DistributedCacheHealthy;
        row.SearchServiceStatus = Truncate(req.SearchServiceStatus, 30);
        row.DistributedCacheStatus = Truncate(req.DistributedCacheStatus, 30);
        row.SearchCrawlStatus = Truncate(req.SearchCrawlStatus, 30);
        row.SearchCrawlDurationMinutes = req.SearchCrawlDurationMinutes;
        row.SearchQueryErrorCount = req.SearchQueryErrorCount;
        row.SearchCrawlErrorCount = req.SearchCrawlErrorCount;
        row.OfficeOnlineHealthy = req.OfficeOnlineHealthy;
        row.OfficeOnlineStatus = Truncate(req.OfficeOnlineStatus, 200);
        row.Reasons = Truncate(req.Reasons, 2000);
        await _db.SaveChangesAsync(ct);

        // A snapshot is a point-in-time replacement. Replaying the same collector/time
        // must not duplicate findings or leave removed Health Analyzer reports active.
        var oldFindings = await _db.SharePointHealthFindings
            .Where(x => x.SnapshotId == row.Id)
            .ToListAsync(ct);
        var oldServices = await _db.SharePointServiceStatuses
            .Where(x => x.SnapshotId == row.Id)
            .ToListAsync(ct);
        if (oldFindings.Count > 0) _db.SharePointHealthFindings.RemoveRange(oldFindings);
        if (oldServices.Count > 0) _db.SharePointServiceStatuses.RemoveRange(oldServices);

        var findings = (req.HealthFindings ?? Array.Empty<PlatformHealthFindingRequest>())
            .Where(x => !string.IsNullOrWhiteSpace(x.Title))
            .Take(500)
            .Select(x => new SharePointHealthFinding
            {
                SnapshotId = row.Id,
                Title = Truncate(x.Title, 500) ?? "(untitled)",
                Severity = Truncate(x.Severity, 50),
                Category = Truncate(x.Category, 200),
                Explanation = Truncate(x.Explanation, 8000),
                Remedy = Truncate(x.Remedy, 8000),
                ReportStatus = Truncate(x.ReportStatus, 50),
                SourceUrl = Truncate(x.SourceUrl, 1000)
            }).ToList();
        var services = (req.ServiceStatuses ?? Array.Empty<PlatformServiceStatusRequest>())
            .Where(x => !string.IsNullOrWhiteSpace(x.ServiceName))
            .GroupBy(x => x.ServiceName.Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .Take(500)
            .Select(x => new SharePointServiceStatus
            {
                SnapshotId = row.Id,
                ServiceName = Truncate(x.ServiceName, 300) ?? "unknown",
                ServiceType = Truncate(x.ServiceType, 300),
                Status = Truncate(x.Status, 50),
                Healthy = x.Healthy
            }).ToList();
        if (findings.Count > 0) _db.SharePointHealthFindings.AddRange(findings);
        if (services.Count > 0) _db.SharePointServiceStatuses.AddRange(services);
        await _db.SaveChangesAsync(ct);

        return new
        {
            snapshotId = row.Id,
            serverNodeId = row.ServerNodeId,
            machineName = row.MachineName,
            collectedAtUtc = row.CollectedAtUtc,
            healthAnalyzerCriticalCount = row.HealthAnalyzerCriticalCount,
            healthFindingCount = findings.Count,
            timerJobFailureCount = row.TimerJobFailureCount,
            searchServiceHealthy = row.SearchServiceHealthy,
            searchCrawlStatus = row.SearchCrawlStatus,
            officeOnlineHealthy = row.OfficeOnlineHealthy,
            serviceStatusCount = services.Count
        };
    }

    private static DateTime NormalizeUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
    };

    private static string? Truncate(string? value, int max)
        => string.IsNullOrWhiteSpace(value) ? null : (value.Length <= max ? value.Trim() : value.Trim()[..max]);
}
