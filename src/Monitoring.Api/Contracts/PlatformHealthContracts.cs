namespace Monitoring.Api.Contracts;

/// <summary>
/// Farm-side platform-health snapshot. Counts are nullable because "source unavailable"
/// is different from "zero findings".
/// </summary>
public sealed record PlatformHealthRequest(
    string? AgentId,
    string? MachineName,
    string? FarmId,
    DateTime? CollectedAtUtc,
    int? HealthAnalyzerCriticalCount,
    int? HealthAnalyzerWarningCount,
    int? HealthAnalyzerSuccessCount,
    int? TimerJobFailureCount,
    int? TimerJobSucceededCount,
    int? TimerJobHistoryCount,
    bool? WfeServiceHealthy,
    bool? SearchServiceHealthy,
    bool? DistributedCacheHealthy,
    string? SearchServiceStatus,
    string? DistributedCacheStatus,
    string? Reasons,
    string? SearchCrawlStatus = null,
    int? SearchCrawlDurationMinutes = null,
    int? SearchQueryErrorCount = null,
    int? SearchCrawlErrorCount = null,
    bool? OfficeOnlineHealthy = null,
    string? OfficeOnlineStatus = null,
    IReadOnlyList<PlatformHealthFindingRequest>? HealthFindings = null,
    IReadOnlyList<PlatformServiceStatusRequest>? ServiceStatuses = null);

public sealed record PlatformHealthFindingRequest(
    string Title,
    string? Severity = null,
    string? Category = null,
    string? Explanation = null,
    string? Remedy = null,
    string? ReportStatus = null,
    string? SourceUrl = null);

public sealed record PlatformServiceStatusRequest(
    string ServiceName,
    string? ServiceType = null,
    string? Status = null,
    bool? Healthy = null);
