using Microsoft.EntityFrameworkCore;
using Monitoring.Infrastructure.Entities;

namespace Monitoring.Infrastructure;

/// <summary>
/// 监控中心数据库上下文。承载设计文档第 9 节与 29.13 的全部表。
/// 通过 EFCore.NamingConventions 的 snake_case 约定映射列名，与 SQL Server 初始化脚本一致。
/// 同时支持 SQL Server（生产）与 SQLite（测试/演示）。
/// </summary>
public class MonitoringDbContext : DbContext
{
    public MonitoringDbContext(DbContextOptions<MonitoringDbContext> options) : base(options) { }

    // 基础配置
    public DbSet<MonitoringEnvironment> Environments => Set<MonitoringEnvironment>();
    public DbSet<ServerNode> ServerNodes => Set<ServerNode>();
    public DbSet<WebApplication> WebApplications => Set<WebApplication>();
    public DbSet<ContentDatabase> ContentDatabases => Set<ContentDatabase>();
    public DbSet<SiteCollection> SiteCollections => Set<SiteCollection>();

    // 快照与指标
    public DbSet<SiteDailySnapshot> SiteDailySnapshots => Set<SiteDailySnapshot>();
    public DbSet<ContentDbDailySnapshot> ContentDbDailySnapshots => Set<ContentDbDailySnapshot>();
    public DbSet<IisRequestRaw> IisRequestRaws => Set<IisRequestRaw>();
    public DbSet<Request5minSummary> Request5minSummaries => Set<Request5minSummary>();
    public DbSet<RequestQuality5min> RequestQuality5mins => Set<RequestQuality5min>();
    public DbSet<IisUserActivity5min> IisUserActivities => Set<IisUserActivity5min>();
    public DbSet<SqlConnection1min> SqlConnections => Set<SqlConnection1min>();
    public DbSet<SqlRequest1min> SqlRequests => Set<SqlRequest1min>();
    public DbSet<SqlWaitDelta5min> SqlWaitDeltas => Set<SqlWaitDelta5min>();
    public DbSet<SqlFileIo1min> SqlFileIos => Set<SqlFileIo1min>();
    public DbSet<ServerPerf1min> ServerPerfs => Set<ServerPerf1min>();
    public DbSet<ServerPerfDetail1min> ServerPerfDetails => Set<ServerPerfDetail1min>();
    public DbSet<W3wpProcess1min> W3wpProcesses => Set<W3wpProcess1min>();
    public DbSet<SqlPerf1min> SqlPerfs => Set<SqlPerf1min>();

    // 预警与评分
    public DbSet<AlertRule> AlertRules => Set<AlertRule>();
    public DbSet<AlertEvent> AlertEvents => Set<AlertEvent>();
    public DbSet<AlertRuntimeStateEntity> AlertRuntimeStates => Set<AlertRuntimeStateEntity>();
    public DbSet<MaintenanceWindow> MaintenanceWindows => Set<MaintenanceWindow>();
    public DbSet<SiteRiskScoreDaily> SiteRiskScores => Set<SiteRiskScoreDaily>();

    // 归档
    public DbSet<ArchivePolicy> ArchivePolicies => Set<ArchivePolicy>();
    public DbSet<ArchiveItem> ArchiveItems => Set<ArchiveItem>();
    public DbSet<ArchiveJob> ArchiveJobs => Set<ArchiveJob>();
    public DbSet<ArchiveEvent> ArchiveEvents => Set<ArchiveEvent>();
    public DbSet<ArchiveContentRef> ArchiveContentRefs => Set<ArchiveContentRef>();
    public DbSet<ArchiveStorageSetting> ArchiveStorageSettings => Set<ArchiveStorageSetting>();
    public DbSet<ArchiveAgentWorker> ArchiveAgentWorkers => Set<ArchiveAgentWorker>();
    public DbSet<ArchiveAgentSite> ArchiveAgentSites => Set<ArchiveAgentSite>();
    public DbSet<ArchiveScanItem> ArchiveScanItems => Set<ArchiveScanItem>();
    public DbSet<ArchiveSiteTreeNode> ArchiveSiteTreeNodes => Set<ArchiveSiteTreeNode>();
    public DbSet<DocAccessSummaryEntity> DocAccessSummaries => Set<DocAccessSummaryEntity>();
    public DbSet<AccessCollectorStateEntity> AccessCollectorStates => Set<AccessCollectorStateEntity>();
    public DbSet<ArchiveOpenAudit> ArchiveOpenAudits => Set<ArchiveOpenAudit>();
    public DbSet<ArchiveScanState> ArchiveScanStates => Set<ArchiveScanState>();

    // 平台
    public DbSet<AgentToken> AgentTokens => Set<AgentToken>();
    public DbSet<AuditLog> AuditLogs => Set<AuditLog>();
    public DbSet<AgentModuleDesiredConfig> AgentModuleDesiredConfigs => Set<AgentModuleDesiredConfig>();
    public DbSet<AgentModuleRuntimeStatus> AgentModuleRuntimeStatuses => Set<AgentModuleRuntimeStatus>();
    public DbSet<IngestBatch> IngestBatches => Set<IngestBatch>();
    public DbSet<NotificationSetting> NotificationSettings => Set<NotificationSetting>();
    public DbSet<NotificationLog> NotificationLogs => Set<NotificationLog>();
    public DbSet<SpAuditEvent> SpAuditEvents => Set<SpAuditEvent>();
    public DbSet<SpViewAccess> SpViewAccesses => Set<SpViewAccess>();

    // 基线
    public DbSet<MetricBaseline> MetricBaselines => Set<MetricBaseline>();

    // 新增采集表
    public DbSet<EventLogRaw> EventLogRaws => Set<EventLogRaw>();
    public DbSet<UlsLogRaw> UlsLogRaws => Set<UlsLogRaw>();
    public DbSet<AppPoolStatusRow> AppPoolStatuses => Set<AppPoolStatusRow>();
    public DbSet<WindowsServiceStatusRow> WindowsServiceStatuses => Set<WindowsServiceStatusRow>();
    public DbSet<SqlDeadlock1min> SqlDeadlocks => Set<SqlDeadlock1min>();
    public DbSet<SqlTempDb1min> SqlTempDbs => Set<SqlTempDb1min>();
    public DbSet<SqlDatabaseLog1min> SqlDatabaseLogs => Set<SqlDatabaseLog1min>();    public DbSet<SqlBackupHistory> SqlBackupHistories => Set<SqlBackupHistory>();

    // SQL 深度诊断
    public DbSet<SqlTopQuery> SqlTopQueries => Set<SqlTopQuery>();
    public DbSet<SqlIndexHealth> SqlIndexHealths => Set<SqlIndexHealth>();
    public DbSet<SqlAgReplica> SqlAgReplicas => Set<SqlAgReplica>();

    // 多级 rollup 与回补
    public DbSet<RequestHourlySummary> RequestHourlySummaries => Set<RequestHourlySummary>();
    public DbSet<RequestDailySummary> RequestDailySummaries => Set<RequestDailySummary>();
    public DbSet<DirtyAggregationWindow> DirtyAggregationWindows => Set<DirtyAggregationWindow>();
    public DbSet<AggregationCheckpoint> AggregationCheckpoints => Set<AggregationCheckpoint>();
    public DbSet<UlsLogSummary> UlsLogSummaries => Set<UlsLogSummary>();
    public DbSet<ServerPerfHourly> ServerPerfHourlies => Set<ServerPerfHourly>();
    public DbSet<CapacityHourly> CapacityHourlies => Set<CapacityHourly>();
    public DbSet<SqlPerfHourly> SqlPerfHourlies => Set<SqlPerfHourly>();
    public DbSet<SharePointHealthHourly> SharePointHealthHourlies => Set<SharePointHealthHourly>();
    public DbSet<SharePointHealthSnapshot> SharePointHealthSnapshots => Set<SharePointHealthSnapshot>();
    public DbSet<WorkerHeartbeat> WorkerHeartbeats => Set<WorkerHeartbeat>();
    public DbSet<LoadTestRun> LoadTestRuns => Set<LoadTestRun>();
    public DbSet<LoadTestStep> LoadTestSteps => Set<LoadTestStep>();
    public DbSet<CapacityChangeEvent> CapacityChangeEvents => Set<CapacityChangeEvent>();
    public DbSet<AvailabilityProbeTarget> AvailabilityProbeTargets => Set<AvailabilityProbeTarget>();
    public DbSet<AvailabilityProbeResult> AvailabilityProbeResults => Set<AvailabilityProbeResult>();
    public DbSet<ClientLatencyObservation> ClientLatencyObservations => Set<ClientLatencyObservation>();
    public DbSet<SharePointHealthFinding> SharePointHealthFindings => Set<SharePointHealthFinding>();
    public DbSet<SharePointServiceStatus> SharePointServiceStatuses => Set<SharePointServiceStatus>();
    public DbSet<ProcessForensicsSnapshot> ProcessForensicsSnapshots => Set<ProcessForensicsSnapshot>();
    public DbSet<ProcessActivityLatest> ProcessActivityLatest => Set<ProcessActivityLatest>();
    public DbSet<ProcessActivityHistory> ProcessActivityHistory => Set<ProcessActivityHistory>();
    public DbSet<ProcessActivityRequest> ProcessActivityRequests => Set<ProcessActivityRequest>();
    public DbSet<ProcessActivityResult> ProcessActivityResults => Set<ProcessActivityResult>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        // —— 唯一约束 ——
        b.Entity<MonitoringEnvironment>().HasIndex(x => x.Code).IsUnique();
        b.Entity<AlertRule>().HasIndex(x => x.RuleCode).IsUnique();
        b.Entity<IngestBatch>().HasIndex(x => x.BatchId).IsUnique();
        b.Entity<AgentToken>().HasIndex(x => x.AgentId).IsUnique();
        b.Entity<AgentToken>().HasIndex(x => x.ServerNodeId);
        b.Entity<AgentToken>().HasOne<ServerNode>().WithMany().HasForeignKey(x => x.ServerNodeId)
            .OnDelete(DeleteBehavior.Restrict);
        b.Entity<ServerNode>().HasIndex(x => x.AgentId).IsUnique();
        b.Entity<SiteRiskScoreDaily>().HasIndex(x => new { x.ScoreDate, x.SiteCollectionId }).IsUnique();
        b.Entity<SiteDailySnapshot>().HasIndex(x => new { x.SnapshotDate, x.SiteCollectionId }).IsUnique();
        b.Entity<ContentDbDailySnapshot>().HasIndex(x => new { x.SnapshotDate, x.ContentDatabaseId }).IsUnique();
        b.Entity<IisRequestRaw>().HasIndex(x => x.LineKey).IsUnique();

        // —— 查询索引（设计文档 9.4）——
        b.Entity<IisRequestRaw>().HasIndex(x => new { x.RequestTime, x.SiteCollectionId, x.RequestType, x.StatusCode });
        b.Entity<IisRequestRaw>().HasIndex(x => new { x.RequestTime, x.Username, x.Action });
        b.Entity<IisRequestRaw>().HasIndex(x => new { x.IsAnomaly, x.RequestTime }); // 支撑异常分级保留删除
        b.Entity<IisRequestRaw>().HasIndex(x => new { x.RequestTime, x.TimeTakenMs }); // 支撑 slow-requests 时间窗内按耗时排序
        b.Entity<Request5minSummary>().HasIndex(x => new { x.BucketStart, x.SiteCollectionId, x.RequestType });
        b.Entity<RequestQuality5min>().HasIndex(x => new { x.BucketStart, x.ServerId, x.RequestType });
        b.Entity<RequestQuality5min>().Property(x => x.Auth401Count).HasColumnName("auth401_count");
        b.Entity<RequestQuality5min>().Property(x => x.P50Ms).HasColumnName("p50_ms");
        b.Entity<RequestQuality5min>().Property(x => x.P75Ms).HasColumnName("p75_ms");
        b.Entity<RequestQuality5min>().Property(x => x.P95Ms).HasColumnName("p95_ms");
        b.Entity<RequestQuality5min>().Property(x => x.P99Ms).HasColumnName("p99_ms");
        b.Entity<RequestQuality5min>().Property(x => x.Slow1sCount).HasColumnName("slow1s_count");
        b.Entity<RequestQuality5min>().Property(x => x.Slow3sCount).HasColumnName("slow3s_count");
        b.Entity<RequestQuality5min>().Property(x => x.Slow5sCount).HasColumnName("slow5s_count");
        b.Entity<RequestQuality5min>().Property(x => x.FileSize1To10MbCount).HasColumnName("file_size_1_10mb_count");
        b.Entity<RequestQuality5min>().Property(x => x.FileSize10To100MbCount).HasColumnName("file_size_10_100mb_count");
        b.Entity<RequestQuality5min>().Property(x => x.FileSizeOver100MbCount).HasColumnName("file_size_over_100mb_count");
        b.Entity<IisUserActivity5min>().HasIndex(x => x.GroupKey).IsUnique();
        b.Entity<IisUserActivity5min>().HasIndex(x => new { x.BucketStart, x.Username });
        b.Entity<IisUserActivity5min>().HasIndex(x => new { x.BucketStart, x.ClientFamily, x.IsWebDav });
        b.Entity<IisUserActivity5min>().HasIndex(x => new { x.BucketStart, x.SiteCollectionId });
        b.Entity<SqlConnection1min>().HasIndex(x => new { x.CollectTime, x.DatabaseName, x.HostName, x.ProgramName });
        b.Entity<SqlRequest1min>().HasIndex(x => new { x.CollectTime, x.DatabaseName });
        b.Entity<SqlConnection1min>().HasIndex(x => new { x.SqlServerId, x.CollectTime })
            .HasDatabaseName("ix_sql_connection_1min_server_time")
            .IncludeProperties(x => new { x.DatabaseName, x.ConnectionCount });
        b.Entity<SqlRequest1min>().HasIndex(x => new { x.SqlServerId, x.CollectTime })
            .HasDatabaseName("ix_sql_request_1min_server_time")
            .IncludeProperties(x => new { x.DatabaseName, x.ActiveRequests, x.BlockedSessions, x.MaxBlockingSeconds });
        b.Entity<SqlWaitDelta5min>().HasIndex(x => new { x.SqlServerId, x.BucketStart })
            .HasDatabaseName("ix_sql_wait_delta_5min_server_time")
            .IncludeProperties(x => new { x.WaitType, x.WaitingTasksDelta, x.WaitTimeMsDelta, x.SignalWaitTimeMsDelta });
        b.Entity<SqlFileIo1min>().HasIndex(x => new { x.SqlServerId, x.CollectTime })
            .HasDatabaseName("ix_sql_file_io_1min_server_time")
            .IncludeProperties(x => new { x.DatabaseName, x.FileType, x.ReadLatencyMs, x.WriteLatencyMs });
        b.Entity<AlertEvent>().HasIndex(x => new { x.Status, x.AlertLevel, x.ObjectType, x.LastTriggeredAt });
        b.Entity<AlertRuntimeStateEntity>().HasIndex(x => new { x.RuleId, x.ObjectType, x.ObjectId }).IsUnique();
        b.Entity<MaintenanceWindow>().HasIndex(x => new { x.StartUtc, x.EndUtc });
        b.Entity<ServerPerf1min>().HasIndex(x => new { x.CollectTime, x.ServerId });
        b.Entity<ServerPerfDetail1min>().HasIndex(x => new { x.CollectTime, x.ServerId }).IsUnique();
        b.Entity<W3wpProcess1min>().HasIndex(x => new { x.CollectTime, x.ServerId, x.ProcessInstance }).IsUnique();
        b.Entity<SqlPerf1min>().HasIndex(x => new { x.CollectTime, x.SqlServerId }).IsUnique();
        b.Entity<ArchiveJob>().HasIndex(x => new { x.Status, x.JobType, x.Priority });
        b.Entity<ArchiveJob>().HasIndex(x => new { x.ArchiveId, x.JobType, x.Status });
        // PRD V1.1 R10/A13：claim 覆盖索引（与 sql/34 的 ix_archive_job_site_status 一致——
        // EnsureCreated/EF 迁移建库必须与升级脚本对齐，否则新库 claim 走全表扫）
        b.Entity<ArchiveJob>().HasIndex(x => new { x.SiteUrl, x.Status })
            .IncludeProperties(x => new { x.Priority, x.LeaseUntil, x.LeaseOwner, x.ClaimVersion, x.JobType, x.ArchiveId, x.BytesProcessed });
        b.Entity<ArchiveItem>().HasIndex(x => x.Status);
        b.Entity<ArchiveItem>().HasIndex(x => new { x.PolicyId, x.OriginalUrl, x.Status });
        b.Entity<ArchiveItem>().HasIndex(x => new { x.Status, x.PolicyId });
        b.Entity<ArchiveItem>().HasIndex(x => new { x.Status, x.SiteUrl });
        // PRD V1.1 A11/R10：url_hash 幂等唯一索引（与 sql/34 的 ux_archive_item_site_url 一致——
        // 过滤索引允许多个 NULL；EnsureCreated/EF 迁移建库必须与升级脚本对齐，否则并发扫描幂等兜底失效）
        b.Entity<ArchiveItem>().HasIndex(x => x.UrlHash).IsUnique().HasFilter("[url_hash] IS NOT NULL");
        // 与 sql/34 的 ix_archive_item_site_status 列序对齐（claim/监控按 site+status 过滤）
        b.Entity<ArchiveItem>().HasIndex(x => new { x.SiteUrl, x.Status });
        b.Entity<ArchiveAgentWorker>().HasIndex(x => new { x.AgentId, x.WorkerSlot }).IsUnique();
        b.Entity<ArchiveAgentWorker>().HasIndex(x => new { x.SiteUrl, x.Status });
        // PRD v3 R6：Agent 与网站集绑定（一机一 Agent 可绑多站点），claim 按本表过滤
        b.Entity<ArchiveAgentSite>().HasIndex(x => new { x.AgentId, x.SiteUrl }).IsUnique();
        b.Entity<ArchiveAgentSite>().HasIndex(x => x.SiteUrl);
        // PRD v3 R4/R5：FastScan 候选（幂等键 = runId + 规范化 URL），复核状态用于扫描观测
        b.Entity<ArchiveScanItem>().HasIndex(x => new { x.RunId, x.FullUrlNorm }).IsUnique();
        b.Entity<ArchiveScanItem>().HasIndex(x => new { x.PolicyId, x.ReviewStatus });
        // 管理中心"选择归档目录"的目录树：站点 + 路径唯一（Agent 整片覆盖式上报）
        b.Entity<ArchiveSiteTreeNode>().HasIndex(x => new { x.SiteUrl, x.Path }).IsUnique();
        b.Entity<ArchiveSiteTreeNode>().HasIndex(x => x.SitePath);
        // PRD v3 R3：访问热度汇总与采集可信起点
        b.Entity<DocAccessSummaryEntity>().HasIndex(x => x.DocUrlNorm).IsUnique();
        b.Entity<DocAccessSummaryEntity>().HasIndex(x => new { x.SiteUrl, x.LastAccessUtc });
        // 显式列名：EF 默认会把 AccessCount180d 生成 access_count180d，与 sql/38 的 access_count_180d 不一致
        // （实测在农场库上导致 "列名 access_count180d 无效" 500）。
        b.Entity<DocAccessSummaryEntity>().Property(x => x.AccessCount30d).HasColumnName("access_count_30d");
        b.Entity<DocAccessSummaryEntity>().Property(x => x.AccessCount180d).HasColumnName("access_count_180d");
        b.Entity<DocAccessSummaryEntity>().Property(x => x.AccessCount365d).HasColumnName("access_count_365d");
        b.Entity<AccessCollectorStateEntity>().HasIndex(x => x.CollectorKey).IsUnique();
        b.Entity<ArchiveOpenAudit>().HasIndex(x => new { x.ArchiveId, x.OccurredUtc });
        // PolicyId 是业务主键（= archive_policy.id），由应用显式赋值，绝非自增——否则 EnsureCreated 会建 IDENTITY 列，
        // 应用 INSERT 显式带 policy_id 时报"标识列不能显式插入值"
        b.Entity<ArchiveScanState>().Property(x => x.PolicyId).ValueGeneratedNever();
        b.Entity<ArchiveScanState>().HasIndex(x => x.SiteUrl);
        b.Entity<SiteCollection>().HasIndex(x => new { x.Host, x.Path });
        b.Entity<MetricBaseline>().HasIndex(x => new { x.MetricName, x.Scope, x.DayOfWeek, x.Hour });
        // event_log_raw / uls_log_raw 的 line_key 用【普通】索引而非唯一：中心侧用 DedupEventLog/DedupUls 做
        // 记录级去重；若设唯一索引，agent 重发/spool 补传撞约束会使整批 INSERT 失败(500)→毒批永久重试
        // （与 IIS 明细同款修复历史；真实环境 2026-06-14 实测）。两 Provider 必须一致：此处去 .IsUnique()
        // 是唯一影响 SQLite(EnsureCreated) 的收敛点，SQL Server 侧由 sql/18 兜底降级。
        b.Entity<EventLogRaw>().HasIndex(x => x.LineKey);
        b.Entity<EventLogRaw>().HasIndex(x => new { x.TimeCreated, x.ServerId, x.LogName });
        b.Entity<UlsLogRaw>().HasIndex(x => x.LineKey);
        b.Entity<UlsLogRaw>().HasIndex(x => new { x.Timestamp, x.ServerId, x.Level });
        b.Entity<AppPoolStatusRow>().HasIndex(x => new { x.CollectTime, x.ServerId });
        b.Entity<WindowsServiceStatusRow>().HasIndex(x => new { x.CollectTime, x.ServerId });
        b.Entity<SqlDeadlock1min>().HasIndex(x => new { x.EventTime, x.SqlServerId, x.DatabaseName });
        b.Entity<SqlTempDb1min>().HasIndex(x => new { x.CollectTime, x.SqlServerId });
        b.Entity<SqlBackupHistory>().HasIndex(x => new { x.DatabaseName, x.BackupFinish });
        b.Entity<SqlTopQuery>().HasIndex(x => new { x.CollectTime, x.SqlServerId, x.QueryHash });
        b.Entity<SqlIndexHealth>().HasIndex(x => new { x.CollectTime, x.SqlServerId, x.Kind });
        b.Entity<SqlAgReplica>().HasIndex(x => new { x.CollectTime, x.SqlServerId });
        b.Entity<RequestHourlySummary>().HasIndex(x => new { x.BucketStart, x.SiteCollectionId, x.RequestType });
        b.Entity<RequestDailySummary>().HasIndex(x => new { x.BucketStart, x.SiteCollectionId, x.RequestType });
        b.Entity<DirtyAggregationWindow>().HasIndex(x => new { x.Processed, x.BucketStart });
        b.Entity<UlsLogSummary>().HasIndex(x => new { x.BucketStart, x.ServerId, x.Level });
        b.Entity<UlsLogSummary>().HasIndex(x => new { x.BucketStart, x.Product, x.Category });
        b.Entity<ServerPerfHourly>().HasIndex(x => new { x.BucketStart, x.ServerId }).IsUnique();
        b.Entity<CapacityHourly>().HasIndex(x => new { x.BucketStart, x.ServerId }).IsUnique();
        b.Entity<SqlPerfHourly>().HasIndex(x => new { x.BucketStart, x.SqlServerId }).IsUnique();
        b.Entity<SharePointHealthHourly>().HasIndex(x => new { x.BucketStart, x.ServerId }).IsUnique();
        b.Entity<SharePointHealthSnapshot>().HasIndex(x => new { x.CollectorId, x.CollectedAtUtc }).IsUnique();
        b.Entity<SharePointHealthSnapshot>().HasIndex(x => new { x.MachineName, x.CollectedAtUtc });
        b.Entity<SharePointHealthSnapshot>().HasIndex(x => new { x.ServerNodeId, x.CollectedAtUtc });
        b.Entity<LoadTestRun>().HasIndex(x => x.StartedUtc);
        b.Entity<WorkerHeartbeat>().Property(x => x.Id).ValueGeneratedNever();
        b.Entity<LoadTestStep>().HasIndex(x => new { x.RunId, x.PercentOfTarget }).IsUnique();
        b.Entity<LoadTestStep>().Property(x => x.StartedUtc).HasColumnName("started_utc");
        b.Entity<LoadTestStep>().Property(x => x.FinishedUtc).HasColumnName("finished_utc");
        b.Entity<LoadTestStep>().Property(x => x.P50Ms).HasColumnName("p50_ms");
        b.Entity<LoadTestStep>().Property(x => x.P75Ms).HasColumnName("p75_ms");
        b.Entity<LoadTestStep>().Property(x => x.P95Ms).HasColumnName("p95_ms");
        b.Entity<LoadTestStep>().Property(x => x.P99Ms).HasColumnName("p99_ms");
        b.Entity<LoadTestStep>().Property(x => x.WfeCpuP95).HasColumnName("wfe_cpu_p95");
        b.Entity<LoadTestStep>().Property(x => x.SqlCpuP95).HasColumnName("sql_cpu_p95");
        b.Entity<CapacityChangeEvent>().HasIndex(x => x.OccurredUtc);
        b.Entity<CapacityChangeEvent>().HasIndex(x => new { x.EnvironmentId, x.OccurredUtc });
        b.Entity<AvailabilityProbeTarget>().HasIndex(x => new { x.Enabled, x.UpdatedUtc });
        b.Entity<AvailabilityProbeResult>().HasIndex(x => new { x.TargetId, x.StartedUtc });
        b.Entity<AvailabilityProbeResult>().HasIndex(x => new { x.Success, x.StartedUtc });
        b.Entity<ClientLatencyObservation>().HasIndex(x => x.RecordedAtUtc);
        b.Entity<SharePointHealthFinding>().HasIndex(x => new { x.SnapshotId, x.Severity });
        b.Entity<SharePointServiceStatus>().HasIndex(x => new { x.SnapshotId, x.ServiceName }).IsUnique();
        b.Entity<ProcessForensicsSnapshot>().HasIndex(x => new { x.ServerId, x.CollectTime });
        b.Entity<ProcessForensicsSnapshot>().HasIndex(x => new { x.PrimaryProcessName, x.CollectTime });
        b.Entity<ServerPerfHourly>().Property(x => x.ProcessorQueueP95).HasColumnName("processor_queue_p95");
        b.Entity<ServerPerfHourly>().Property(x => x.MemoryAvailableAvgPercent).HasColumnName("memory_available_avg_percent");
        b.Entity<ServerPerfHourly>().Property(x => x.DiskReadLatencyMsP95).HasColumnName("disk_read_latency_ms_p95");
        b.Entity<ServerPerfHourly>().Property(x => x.DiskWriteLatencyMsP95).HasColumnName("disk_write_latency_ms_p95");
        b.Entity<ServerPerfHourly>().Property(x => x.DiskReadIopsAvg).HasColumnName("disk_read_iops_avg");
        b.Entity<ServerPerfHourly>().Property(x => x.DiskWriteIopsAvg).HasColumnName("disk_write_iops_avg");
        b.Entity<ServerPerfHourly>().Property(x => x.NicUtilizationPercentP95).HasColumnName("nic_utilization_percent_p95");
        b.Entity<ServerPerfHourly>().Property(x => x.AspnetRequestsPerSecAvg).HasColumnName("aspnet_requests_per_sec_avg");
        b.Entity<ServerPerfHourly>().Property(x => x.AspnetRequestsExecutingP95).HasColumnName("aspnet_requests_executing_p95");
        b.Entity<ServerPerfHourly>().Property(x => x.AspnetRequestsRejectedTotal).HasColumnName("aspnet_requests_rejected_total");
        b.Entity<ServerPerfHourly>().Property(x => x.GcTimePercentP95).HasColumnName("gc_time_percent_p95");
        b.Entity<ServerPerfHourly>().Property(x => x.PagesPerSecAvg).HasColumnName("pages_per_sec_avg");
        b.Entity<ServerPerfHourly>().Property(x => x.W3wpCpuPercentP95).HasColumnName("w3wp_cpu_percent_p95");
        b.Entity<ServerPerfHourly>().Property(x => x.W3wpPrivateBytesMax).HasColumnName("w3wp_private_bytes_max");
        b.Entity<ServerPerfHourly>().Property(x => x.W3wpThreadsMax).HasColumnName("w3wp_threads_max");
        b.Entity<CapacityHourly>().Property(x => x.PeakActiveUsers5m).HasColumnName("peak_active_users_5m");
        b.Entity<CapacityHourly>().Property(x => x.P95Ms).HasColumnName("p95_ms");
        b.Entity<CapacityHourly>().Property(x => x.P99Ms).HasColumnName("p99_ms");
        b.Entity<CapacityHourly>().Property(x => x.P50Ms).HasColumnName("p50_ms");
        b.Entity<CapacityHourly>().Property(x => x.P75Ms).HasColumnName("p75_ms");
        b.Entity<CapacityHourly>().Property(x => x.Slow1sCount).HasColumnName("slow1s_count");
        b.Entity<CapacityHourly>().Property(x => x.Slow3sCount).HasColumnName("slow3s_count");
        b.Entity<CapacityHourly>().Property(x => x.Slow5sCount).HasColumnName("slow5s_count");
        b.Entity<CapacityHourly>().Property(x => x.StaticRequestCount).HasColumnName("static_request_count");
        b.Entity<CapacityHourly>().Property(x => x.Auth401Count).HasColumnName("auth401_count");
        b.Entity<CapacityHourly>().Property(x => x.FileSizeSmallCount).HasColumnName("file_size_small_count");
        b.Entity<CapacityHourly>().Property(x => x.FileSize1To10MbCount).HasColumnName("file_size_1_10mb_count");
        b.Entity<CapacityHourly>().Property(x => x.FileSize10To100MbCount).HasColumnName("file_size_10_100mb_count");
        b.Entity<CapacityHourly>().Property(x => x.FileSizeOver100MbCount).HasColumnName("file_size_over_100mb_count");
        // EFCore.NamingConventions 不会在 503 和 Count 之间插入下划线；显式对齐历史表约定。
        b.Entity<CapacityHourly>().Property(x => x.Status503Count).HasColumnName("status503count");
        b.Entity<CapacityHourly>().Property(x => x.WebDavOperationCount).HasColumnName("webdav_operation_count");
        b.Entity<SpAuditEvent>().HasIndex(x => x.DedupKey).IsUnique();
        b.Entity<SpAuditEvent>().HasIndex(x => new { x.OccurredUtc, x.UserLogin });
        b.Entity<SpAuditEvent>().HasIndex(x => new { x.OccurredUtc, x.EventType });
        b.Entity<SpAuditEvent>().HasIndex(x => new { x.SiteId, x.OccurredUtc });
        b.Entity<SpViewAccess>().HasIndex(x => x.GroupKey).IsUnique();
        b.Entity<SpViewAccess>().HasIndex(x => new { x.AccessDate, x.DocLocation });
        b.Entity<SpViewAccess>().HasIndex(x => new { x.AccessDate, x.UserLogin });

        base.OnModelCreating(b);
    }
}
