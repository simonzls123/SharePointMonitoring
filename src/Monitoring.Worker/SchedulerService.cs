using Archive.Core.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Monitoring.Domain.Enums;
using Monitoring.Domain.Models;
using Monitoring.Domain.Notifications;
using Monitoring.Infrastructure;
using Monitoring.Infrastructure.Entities;
using Monitoring.Worker.Jobs;

namespace Monitoring.Worker;

/// <summary>
/// 后台调度服务（设计文档 16 调度与频率）。
/// 每分钟评估预警；每 5 分钟聚合 IIS 请求；每天计算 Site 评分、Content DB 预测与归档候选扫描。
/// 每次任务在独立 DI scope 中执行，单个任务异常不影响整体循环。
/// </summary>
public sealed class SchedulerService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ISharePointGateway _gateway;
    private readonly ILogger<SchedulerService> _logger;
    private readonly string? _farmId;
    private readonly bool _agentSideAggregation;
    private readonly int _scanIntervalMinutes;
    private readonly NotificationOptions _notifDefaults;
    private readonly DateTime _startedUtc = DateTime.UtcNow;

    /// <summary>新预警通知委托。若外部显式设置（如测试）则优先使用；否则每轮从 DB 实时解析配置构建。</summary>
    public Func<AlertNotification, CancellationToken, Task>? OnNewAlert { get; set; }

    public SchedulerService(IServiceScopeFactory scopeFactory, ISharePointGateway gateway,
        ILogger<SchedulerService> logger, IConfiguration configuration, NotificationService? notifications = null)
    {
        _scopeFactory = scopeFactory;
        _gateway = gateway;
        _logger = logger;
        _farmId = configuration["Monitoring:FarmId"];
        _agentSideAggregation = configuration.GetValue("Monitoring:AgentSideAggregation", true);
        // PRD V1.1 R7：增量扫描轮询间隔（分钟）。首次启动立即全量扫描建水位，之后按间隔增量扫描。
        _scanIntervalMinutes = Math.Max(5, configuration.GetValue("Archive:ScanIntervalMinutes", 60));
        // appsettings 默认；运行时每轮叠加 DB 覆盖层（notification_setting），"通知设置"页改动即时生效、无需重启 Worker。
        _notifDefaults = new NotificationOptions();
        configuration.GetSection("Monitoring:Notification").Bind(_notifDefaults);
        _ = notifications; // 兼容旧 DI 注入；邮件配置改为每轮 DB 实时解析（见 RunAlertAsync）
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("SchedulerService 启动");
        await SafeRun("Worker 心跳", RunHeartbeatAsync, stoppingToken);
        await SafeRun("启动日任务", RunDailyAsync, stoppingToken);
        // PRD V1.1 R7：启动即执行一轮扫描（首次全量建水位），之后按 ScanIntervalMinutes 增量扫描
        await SafeRun("归档扫描", RunScanAsync, stoppingToken);
        // 小时容量表首次上线时从仍保留的原始聚合补齐 28 天，否则“还能撑多久”只有上线后的数据。
        await SafeRun("容量历史回填", RunCapacityBackfillAsync, stoppingToken);

        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        long tick = 0;
        var lastDay = DateTime.UtcNow.Date;

        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            tick++;
            await SafeRun("Worker 心跳", RunHeartbeatAsync, stoppingToken);
            await SafeRun("预警评估", RunAlertAsync, stoppingToken);
            await SafeRun("合成事务探针", RunAvailabilityAsync, stoppingToken);
            if (tick % 5 == 0)
                await SafeRun("请求聚合", RunAggregationAsync, stoppingToken);
            if (tick % _scanIntervalMinutes == 0)
                await SafeRun("归档扫描", RunScanAsync, stoppingToken);

            var today = DateTime.UtcNow.Date;
            if (today != lastDay)
            {
                lastDay = today;
                await SafeRun("日任务", RunDailyAsync, stoppingToken);
            }
        }
    }

    private async Task SafeRun(string name, Func<CancellationToken, Task> action, CancellationToken ct)
    {
        try { await action(ct); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _logger.LogError(ex, "任务 {Name} 执行失败", name); await TryNotifyJobFailureAsync(name, ex, ct); }
    }

    private async Task RunAlertAsync(CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MonitoringDbContext>();

        // 邮件通知：外部显式覆盖（测试）优先；否则每轮从 DB 实时解析有效配置（改动即时生效，无需重启）。
        var notify = OnNewAlert;
        if (notify == null)
        {
            var opts = await NotificationSettingsStore.ResolveAsync(db, _notifDefaults, ct);
            var notifier = new NotificationService(opts, new SmtpEmailSender(opts),
                scope.ServiceProvider.GetService<ILogger<NotificationService>>());
            // 发送后在独立 scope 落"发送记录"，不扰动预警评估 db 的变更跟踪
            notify = async (note, c) =>
            {
                var results = await notifier.NotifyAsync(note, c);
                if (results.Count > 0)
                {
                    using var logScope = _scopeFactory.CreateScope();
                    var logDb = logScope.ServiceProvider.GetRequiredService<MonitoringDbContext>();
                    await NotificationLogStore.WriteAsync(logDb, note, note.IsRecovery ? "Recovery" : "Alert", results, DateTime.UtcNow, c);
                }
            };
        }

        var job = new AlertEvaluationJob { OnNewAlert = notify, Logger = _logger };
        var n = await job.RunAsync(db, DateTime.UtcNow, ct);
        if (n > 0) _logger.LogInformation("预警评估新增 {Count} 条", n);
    }

    private async Task RunHeartbeatAsync(CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MonitoringDbContext>();
        var row = await db.WorkerHeartbeats.FirstOrDefaultAsync(x => x.Id == 1, ct);
        if (row == null)
        {
            row = new WorkerHeartbeat { Id = 1, StartedUtc = _startedUtc };
            db.WorkerHeartbeats.Add(row);
        }
        row.LastSeenUtc = DateTime.UtcNow;
        row.Status = "Running";
        row.Version = typeof(SchedulerService).Assembly.GetName().Version?.ToString();
        await db.SaveChangesAsync(ct);
    }

    private async Task RunAvailabilityAsync(CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MonitoringDbContext>();
        var count = await new AvailabilityProbeJob().RunAsync(db, DateTime.UtcNow, ct);
        if (count > 0) _logger.LogInformation("合成事务探针完成 {Count} 个目标", count);
    }

    private async Task RunAggregationAsync(CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        // 各聚合子任务【独立 scope + 容错】：一个子任务失败（如某表 schema 异常）不应连累其余，
        // 尤其不应让 ULS 聚合被前序任务的失败跳过（真实环境 2026-06-14 发现 aggregation_checkpoint
        // 缺 IDENTITY 导致回补抛错、整个聚合周期中断）。每个子任务用独立 DbContext，互不污染变更跟踪。
        if (!_agentSideAggregation)
        {
            await SafeJob("5min 聚合", db =>
            {
                var end = new DateTime(now.Ticks - now.Ticks % TimeSpan.FromMinutes(5).Ticks, DateTimeKind.Utc);
                return new MetricAggregationJob().RunAsync(db, end.AddMinutes(-5), end, ct);
            }, ct);
            // 回补晚到/乱序数据 + 缺口补算 + 维护聚合水位
            await SafeJob("回补", db => new BackfillAggregationJob { Logger = _logger }.RunAsync(db, now, ct), ct);
        }
        // 小时/天级 rollup（增量重算最近窗口）——两种模式都需要，从 5min summary 卷积
        await SafeJob("Rollup", db => new RollupJob().RunAsync(db, now, ct), ct);
        // ULS 诊断日志降采样：把 uls_log_raw 卷成 5 分钟汇总桶（趋势/看板查汇总，不全扫海量明细）
        await SafeJob("ULS 聚合", db => new UlsAggregationJob().RunAsync(db, now, ct), ct);
        // 容量长期趋势：性能 1 分钟 -> 小时；请求/用户 5 分钟 -> 容量小时。
        await SafeJob("性能小时聚合", db => new ServerPerfHourlyJob().RunAsync(db, now, ct), ct);
        await SafeJob("容量小时聚合", db => new CapacityHourlyJob().RunAsync(db, now, ct), ct);
        await SafeJob("SQL 性能小时聚合", db => new SqlPerfHourlyJob().RunAsync(db, now, ct), ct);
        await SafeJob("SharePoint 健康小时聚合", db => new SharePointHealthHourlyJob().RunAsync(db, now, ct), ct);
    }

    /// <summary>在独立 scope 中执行一个聚合子任务，单任务异常不影响同周期其它任务。</summary>
    private async Task SafeJob(string name, Func<MonitoringDbContext, Task> job, CancellationToken ct)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MonitoringDbContext>();
            await job(db);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _logger.LogError(ex, "聚合子任务 {Name} 失败", name); await TryNotifyJobFailureAsync(name, ex, ct); }
    }

    /// <summary>PRD V1.1 R7：归档候选扫描（边扫描边归档 + 幂等增量），按 ScanIntervalMinutes 周期运行。
    /// 传 IServiceScopeFactory：扫描按网站集分组并行时每组使用独立 DbContext（EF 非线程安全）。</summary>
    private async Task RunScanAsync(CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MonitoringDbContext>();
        var now = DateTime.UtcNow;
        var n = await new ArchiveCandidateScanJob(_gateway, _farmId, _scopeFactory) { Logger = _logger }.RunAsync(db, now, ct);
        _logger.LogInformation("归档候选扫描完成：本轮新入队 {Count} 项", n);
    }

    private async Task RunCapacityBackfillAsync(CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MonitoringDbContext>();
        var report = await new CapacityHistoryBackfillJob { Logger = _logger }
            .RunAsync(db, DateTime.UtcNow, days: 28, ct: ct);
        if (report.FilledDays > 0)
            _logger.LogInformation("容量历史回填完成：{Days} 天，容量 {CapacityHours} 小时，WFE {PerfHours} 小时，SQL {SqlPerfHours} 小时",
                report.FilledDays, report.CapacityHours, report.ServerPerfHours, report.SqlPerfHours);
    }

    private async Task RunDailyAsync(CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MonitoringDbContext>();
        var now = DateTime.UtcNow;
        // 内容库每日快照（容量风险/增长预测的数据生产者）——**必须在预测之前**，否则预测读到的是旧数据
        await new ContentDbSnapshotJob { Logger = _logger }.RunAsync(db, now, ct);
        await new ContentDbForecastJob().RunAsync(db, ct);
        await new SiteRiskScoreJob().RunAsync(db, now, ct);
        await new BaselineCalculationJob().RunAsync(db, now, ct);

        // B-2 归档保留到期处置：本轮有到期项则提醒（含当前待审批处置积压）
        var expiredProcessed = await new ArchiveExpiryJob(scope.ServiceProvider.GetService<IArchiveStorage>()) { Logger = _logger }.RunAsync(db, now, ct);
        if (expiredProcessed > 0)
        {
            var pending = await db.ArchiveItems.CountAsync(i => i.Status == "Expired", ct);
            var note = EventNotifier.Event("ARCHIVE_EXPIRY", "归档保留到期待处置", AlertLevel.Yellow, "Archive", null,
                $"本轮到期处置 {expiredProcessed} 项；当前待人工审批处置（Expired）共 {pending} 项，请到归档页处理。", now);
            await EventNotifier.SendEventAsync(db, _notifDefaults, note, _logger, ct);
        }

        var retentionReport = await new DataRetentionJob { Logger = _logger }.RunAsync(db, now, ct);

        // B-4 每日农场健康摘要邮件
        await new DailyDigestJob { Logger = _logger }.RunAsync(db, _notifDefaults, now, ct);

        _logger.LogInformation("日任务完成：评分、预测、候选扫描、基线、清理({TotalDeleted} 行)、摘要", retentionReport.Total);
    }

    private readonly Dictionary<string, DateTime> _lastFailMail = new();

    /// <summary>后台任务失败时发事件邮件（同任务 60 分钟限频，避免持续失败刷屏）。失败不影响主流程。</summary>
    private async Task TryNotifyJobFailureAsync(string name, Exception ex, CancellationToken ct)
    {
        try
        {
            if (_lastFailMail.TryGetValue(name, out var last) && (DateTime.UtcNow - last).TotalMinutes < 60) return;
            _lastFailMail[name] = DateTime.UtcNow;
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MonitoringDbContext>();
            var note = EventNotifier.Event("JOB_FAILED", "后台任务失败：" + name, AlertLevel.Red, "System", name,
                $"后台任务「{name}」执行失败：{ex.Message}", DateTime.UtcNow, detail: ex.ToString());
            await EventNotifier.SendEventAsync(db, _notifDefaults, note, _logger, ct);
        }
        catch { /* 通知失败不影响主流程 */ }
    }
}
