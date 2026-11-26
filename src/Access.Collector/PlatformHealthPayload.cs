using System;
using System.Collections.Generic;

namespace Access.Collector
{
    /// <summary>SharePoint OM platform-health snapshot sent to the center.</summary>
    public sealed class PlatformHealthPayload
    {
        public string AgentId { get; set; } = string.Empty;
        public string MachineName { get; set; } = string.Empty;
        public string? FarmId { get; set; }
        public DateTime CollectedAtUtc { get; set; }
        public int? HealthAnalyzerCriticalCount { get; set; }
        public int? HealthAnalyzerWarningCount { get; set; }
        public int? HealthAnalyzerSuccessCount { get; set; }
        public int? TimerJobFailureCount { get; set; }
        public int? TimerJobSucceededCount { get; set; }
        public int? TimerJobHistoryCount { get; set; }
        public bool? WfeServiceHealthy { get; set; }
        public bool? SearchServiceHealthy { get; set; }
        public bool? DistributedCacheHealthy { get; set; }
        public string? SearchServiceStatus { get; set; }
        public string? DistributedCacheStatus { get; set; }
        public string? SearchCrawlStatus { get; set; }
        public int? SearchCrawlDurationMinutes { get; set; }
        public int? SearchQueryErrorCount { get; set; }
        public int? SearchCrawlErrorCount { get; set; }
        public bool? OfficeOnlineHealthy { get; set; }
        public string? OfficeOnlineStatus { get; set; }
        public List<PlatformHealthFindingPayload> HealthFindings { get; set; } = new();
        public List<PlatformServiceStatusPayload> ServiceStatuses { get; set; } = new();
        public string? Reasons { get; set; }
    }

    public sealed class PlatformHealthFindingPayload
    {
        public string Title { get; set; } = string.Empty;
        public string? Severity { get; set; }
        public string? Category { get; set; }
        public string? Explanation { get; set; }
        public string? Remedy { get; set; }
        public string? ReportStatus { get; set; }
        public string? SourceUrl { get; set; }
    }

    public sealed class PlatformServiceStatusPayload
    {
        public string ServiceName { get; set; } = string.Empty;
        public string? ServiceType { get; set; }
        public string? Status { get; set; }
        public bool? Healthy { get; set; }
    }
}
