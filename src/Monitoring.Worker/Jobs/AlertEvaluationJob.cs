using Microsoft.EntityFrameworkCore;
using Monitoring.Domain.Aggregation;
using Monitoring.Domain.Enums;
using Monitoring.Domain.Models;
using Monitoring.Domain.Rules;
using Monitoring.Infrastructure;
using Monitoring.Infrastructure.Entities;
using System.Security.Cryptography;
using System.Text;

namespace Monitoring.Worker.Jobs;

/// <summary>
/// 预警评估任务（设计文档 11 / 16，1 分钟）。
/// 每个 (规则,对象) 走 AlertRuleEngine 状态机：持续时间累计（DurationMinutes）、静默去重（SilenceMinutes）、
/// 恢复确认（RecoveryPeriods）。指标回落后自动置 Resolved 并发恢复通知；维护窗口内静默不通知。
/// 状态机所需的连续周期计数持久化在 alert_runtime_state 表，跨 1 分钟循环延续。
/// </summary>
public sealed class AlertEvaluationJob
{
    private const double GB = 1024d * 1024 * 1024;
    private readonly AlertRuleEngine _engine = new();

    /// <summary>新预警触发时调用,典型实现为 NotificationService.NotifyAsync。</summary>
    public Func<AlertNotification, CancellationToken, Task>? OnNewAlert { get; set; }

    /// <summary>可选日志（由宿主注入），用于记录通知失败等非致命异常。</summary>
    public ILogger? Logger { get; set; }

    public async Task<int> RunAsync(MonitoringDbContext db, DateTime nowUtc, CancellationToken ct = default)
    {
        var rules = (await db.AlertRules.Where(r => r.Enabled).ToListAsync(ct))
            .ToDictionary(r => r.RuleCode, r => r);

        var windows = await db.MaintenanceWindows
            .Where(w => w.StartUtc <= nowUtc && w.EndUtc > nowUtc).ToListAsync(ct);
        var ctx = new EvalContext(windows);

        // —— Site 容量 ——
        if (rules.TryGetValue("SITE_SIZE", out var siteRule))
        {
            var latest = await db.SiteDailySnapshots.MaxAsync(x => (DateTime?)x.SnapshotDate, ct);
            foreach (var s in await db.SiteDailySnapshots.Where(x => x.SnapshotDate == latest).ToListAsync(ct))
            {
                var gb = s.StorageBytes / GB;
                var name = (await db.SiteCollections.FindAsync(new object[] { s.SiteCollectionId }, ct))?.Url;
                await EvaluateAsync(db, siteRule, _engine.EvaluateLevel(Def(siteRule), gb), "Site", s.SiteCollectionId, name, $"{gb:F1}GB", nowUtc, ctx, ct);
            }
        }

        // —— Content DB 容量 ——
        if (rules.TryGetValue("CONTENT_DB_SIZE", out var dbRule))
        {
            var latest = await db.ContentDbDailySnapshots.MaxAsync(x => (DateTime?)x.SnapshotDate, ct);
            foreach (var s in await db.ContentDbDailySnapshots.Where(x => x.SnapshotDate == latest).ToListAsync(ct))
            {
                var gb = s.DataSizeBytes / GB;
                var name = (await db.ContentDatabases.FindAsync(new object[] { s.ContentDatabaseId }, ct))?.DbName;
                await EvaluateAsync(db, dbRule, _engine.EvaluateLevel(Def(dbRule), gb), "DB", s.ContentDatabaseId, name, $"{gb:F1}GB", nowUtc, ctx, ct);
            }
        }

        // —— 页面 P95 慢请求 ——
        if (rules.TryGetValue("PAGE_P95_SLOW", out var pageRule))
        {
            // 现场缺陷（2026-09-22）：原来取的是**全表最新桶**再过滤 RequestType='Page'。
            // 只要最新的桶里没有 Page 流量（例如只有下载/静态），这条规则就**整轮不评估**——
            // 实测 PAGE_P95_SLOW 的 last_evaluated_at 停在 2026-08-06（18 天前），
            // 期间如果有慢页面告警，也永远不会自动恢复（没人评估 = 状态机不推进）。
            // 正确做法：取**该类型自己的最新桶**；若该桶已陈旧（>30 分钟）则本轮不新增告警，
            // 但把历史告警显式收敛（breach=null），避免"数据源安静后告警永远挂着"。
            var (pageFresh, pageBucket) = await LatestBucketAsync(db, new List<string> { "Page" }, nowUtc, ct);
            if (pageFresh && pageBucket.HasValue)
            {
                var pageStats = await db.Request5minSummaries
                    .Where(r => r.BucketStart == pageBucket.Value && r.RequestType == "Page" && r.SiteCollectionId != null)
                    .GroupBy(r => r.SiteCollectionId!.Value)
                    .Select(g => new { SiteId = g.Key, P95 = g.Max(x => x.P95Ms) })
                    .ToListAsync(ct);
                foreach (var p in pageStats)
                {
                    var name = (await db.SiteCollections.FindAsync(new object[] { p.SiteId }, ct))?.Url;
                    await EvaluateAsync(db, pageRule, _engine.EvaluateLevel(Def(pageRule), p.P95), "Site", p.SiteId, name, $"{p.P95}ms", nowUtc, ctx, ct);
                }
            }
            else
            {
                await ResolveStaleAsync(db, pageRule, "Site", pageBucket, nowUtc, ctx, ct);
            }
        }

        // —— 最新 IIS 窗口的 API P95、5xx 比例与 503 ——
        await EvaluateIisHealthAsync(db, rules, nowUtc, ctx, ct);

        // —— 用户 WebDAV/自动化/批量写与下行流量（滚动 10 分钟）——
        await EvaluateUserActivityAsync(db, rules, nowUtc, ctx, ct);

        // —— SQL 阻塞链 ——
        if (rules.TryGetValue("SQL_BLOCKING_CHAIN", out var blkRule))
        {
            var latest = await db.SqlRequests.OrderByDescending(r => r.CollectTime)
                .Select(r => new { r.DatabaseName, r.MaxBlockingSeconds }).FirstOrDefaultAsync(ct);
            if (latest != null)
            {
                var dbId = await db.ContentDatabases.Where(c => c.DbName == latest.DatabaseName).Select(c => (long?)c.Id).FirstOrDefaultAsync(ct);
                await EvaluateAsync(db, blkRule, _engine.EvaluateLevel(Def(blkRule), latest.MaxBlockingSeconds), "DB", dbId, latest.DatabaseName, $"{latest.MaxBlockingSeconds}s", nowUtc, ctx, ct);
            }
        }

        // —— SQL 死锁（稀疏：仅有死锁的库会被枚举，恢复由扫描兜底）——
        if (rules.TryGetValue("SQL_DEADLOCK", out var dlRule))
        {
            var dlCounts = await db.SqlDeadlocks
                .Where(d => d.EventTime > nowUtc.AddMinutes(-5))
                .GroupBy(d => d.DatabaseName)
                .Select(g => new { DatabaseName = g.Key, Count = g.Count() })
                .ToListAsync(ct);
            foreach (var d in dlCounts)
            {
                var dbId = await db.ContentDatabases.Where(c => c.DbName == d.DatabaseName).Select(c => (long?)c.Id).FirstOrDefaultAsync(ct);
                await EvaluateAsync(db, dlRule, _engine.EvaluateLevel(Def(dlRule), d.Count), "DB", dbId, d.DatabaseName, $"{d.Count} 次/5 分钟", nowUtc, ctx, ct);
            }
        }

        // —— TempDB 使用率 ——
        if (rules.TryGetValue("SQL_TEMPDB_USAGE", out var tdbRule))
        {
            var latest = await db.SqlTempDbs.OrderByDescending(t => t.CollectTime).FirstOrDefaultAsync(ct);
            if (latest != null)
            {
                var pct = (double)latest.UsedPercent;
                await EvaluateAsync(db, tdbRule, _engine.EvaluateLevel(Def(tdbRule), pct), "DB", null, "TempDB", $"{pct:F1}%", nowUtc, ctx, ct);
            }
        }

        // —— R4：SQL_BLOCKING_DURATION（阻塞会话数，5 分钟窗口）——
        if (rules.TryGetValue("SQL_BLOCKING_DURATION", out var blkDurRule))
        {
            var blocked = await db.SqlRequests
                .Where(r => r.CollectTime > nowUtc.AddMinutes(-5))
                .OrderByDescending(r => r.BlockedSessions)
                .Select(r => new { r.DatabaseName, r.BlockedSessions })
                .FirstOrDefaultAsync(ct);
            if (blocked != null && blocked.BlockedSessions > 0)
            {
                var dbId = await db.ContentDatabases.Where(c => c.DbName == blocked.DatabaseName).Select(c => (long?)c.Id).FirstOrDefaultAsync(ct);
                await EvaluateAsync(db, blkDurRule, _engine.EvaluateLevel(Def(blkDurRule), blocked.BlockedSessions),
                    "DB", dbId, blocked.DatabaseName, $"{blocked.BlockedSessions} 个阻塞会话/5 分钟", nowUtc, ctx, ct);
            }
        }

        // —— R4：SQL_DATA_READ_LATENCY / SQL_LOG_WRITE_LATENCY（最新文件 I/O 样本）——
        if ((rules.TryGetValue("SQL_DATA_READ_LATENCY", out var readLatRule) || rules.TryGetValue("SQL_LOG_WRITE_LATENCY", out readLatRule)) && readLatRule != null)
        {
            var ioLatest = await db.SqlFileIos
                .OrderByDescending(f => f.CollectTime)
                .Take(200)
                .ToListAsync(ct);
            foreach (var group in ioLatest.GroupBy(f => f.DatabaseName))
            {
                var dbName = group.Key;
                var dbId = dbName != null ? await db.ContentDatabases.Where(c => c.DbName == dbName).Select(c => (long?)c.Id).FirstOrDefaultAsync(ct) : null;
                var rows = group.GroupBy(f => f.FileType).ToDictionary(g => g.Key, g => g.First());
                if (rows.TryGetValue("ROWS", out var rowsSample)
                    && rules.TryGetValue("SQL_DATA_READ_LATENCY", out var readRule))
                {
                    var ms = (double)rowsSample.ReadLatencyMs;
                    await EvaluateAsync(db, readRule, _engine.EvaluateLevel(Def(readRule), ms),
                        "DB", dbId, dbName ?? "?", $"{ms:F1} ms", nowUtc, ctx, ct);
                }
                if (rows.TryGetValue("LOG", out var logSample)
                    && rules.TryGetValue("SQL_LOG_WRITE_LATENCY", out var writeRule))
                {
                    var ms = (double)logSample.WriteLatencyMs;
                    await EvaluateAsync(db, writeRule, _engine.EvaluateLevel(Def(writeRule), ms),
                        "DB", dbId, dbName ?? "?", $"{ms:F1} ms", nowUtc, ctx, ct);
                }
            }
        }

        // —— R4：SQL_LOG_USAGE（DatabaseCapacity/LogUsage，独立数据源）——
        if (rules.TryGetValue("SQL_LOG_USAGE", out var logUsageRule))
        {
            var logLatest = await db.SqlDatabaseLogs
                .OrderByDescending(l => l.CollectTime)
                .Take(200)
                .ToListAsync(ct);
            foreach (var group in logLatest.GroupBy(l => l.DatabaseName))
            {
                var latest = group.First();
                var pct = (double)latest.LogUsedPercent;
                var dbId = await db.ContentDatabases.Where(c => c.DbName == latest.DatabaseName).Select(c => (long?)c.Id).FirstOrDefaultAsync(ct);
                await EvaluateAsync(db, logUsageRule, _engine.EvaluateLevel(Def(logUsageRule), pct),
                    "DB", dbId, latest.DatabaseName, $"{pct:F1}%", nowUtc, ctx, ct);
            }
        }

        // —— 基线类规则: IIS Connections 高于基线 2/5 倍; 页面请求量高于基线 2/3 倍 ——
        await EvaluateIisConnectionBaselineAsync(db, rules, nowUtc, ctx, ct);
        await EvaluatePageRequestBaselineAsync(db, rules, nowUtc, ctx, ct);

        // —— R4-补：SQL_BACKUP_AGE（数据库备份过期 / 从来没备份过）——
        // 现场缺口（2026-09-23）：内置规则里一条备份规则都没有，而实测内容库 WSS_Content
        // 处于 FULL 恢复模型、**从来没有过完整备份**（连 BACKUP LOG 都被 SQL 拒绝），
        // 日志一路涨到 94% 才由 SQL_LOG_USAGE 报出来。备份是最后一层防线，必须独立成规则。
        if (rules.TryGetValue("SQL_BACKUP_AGE", out var backupRule))
        {
            // 每个库最近一次**完整备份**（type='D'）：分组聚合，只回一行/库，不拉明细。
            var lastFull = await db.SqlBackupHistories
                .Where(b => b.Type == "D")
                .GroupBy(b => b.DatabaseName)
                .Select(g => new { Name = g.Key, Last = g.Max(x => x.BackupFinish) })
                .ToListAsync(ct);

            // 评估对象 = 内容库 ∪ 备份历史里出现过的库（与 SQL_LOG_USAGE 的口径保持一致：
            // 监测看到的库，就要替它检查有没有备份）
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var name in await db.ContentDatabases.Select(c => c.DbName).ToListAsync(ct))
                if (!string.IsNullOrWhiteSpace(name)) names.Add(name);
            foreach (var b in lastFull)
                if (!string.IsNullOrWhiteSpace(b.Name)) names.Add(b.Name);

            var contentDbIds = await db.ContentDatabases
                .Select(c => new { c.Id, c.DbName })
                .ToDictionaryAsync(x => x.DbName, x => x.Id, StringComparer.OrdinalIgnoreCase, ct);

            foreach (var name in names)
            {
                var hit = lastFull.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                double hours;
                string text;
                if (hit == null)
                {
                    // 从来没备份过：按"无限久"处理 → 直接红
                    hours = double.PositiveInfinity;
                    text = "从未做过完整备份";
                }
                else
                {
                    hours = (nowUtc - hit.Last).TotalHours;
                    text = $"{hours:F0} 小时前（{hit.Last:yyyy-MM-dd HH:mm}）";
                }
                var dbId = contentDbIds.TryGetValue(name, out var id) ? id : (long?)null;
                await EvaluateAsync(db, backupRule, _engine.EvaluateLevel(Def(backupRule), hours),
                    "DB", dbId, name, text, nowUtc, ctx, ct);
            }
        }

        // —— AlwaysOn AG 副本健康 ——
        await EvaluateAgHealthAsync(db, rules, nowUtc, ctx, ct);

        // —— Agent 失联 (no-data) ——
        await EvaluateAgentOfflineAsync(db, rules, nowUtc, ctx, ct);

        // —— 事件日志类：Health Analyzer Critical / Timer Job 执行失败 ——
        // 现场缺口（2026-09-22）：这两条内置规则**从来没有被求值**（评测器里没有对应分支），
        // 页面上能改阈值、能启停，但永远不会产生预警。数据其实一直都在采集
        // （event_log_raw：Health Analyzer 122 条 / "Execute method of job definition" 每分钟 1 条）。
        await EvaluateEventLogRulesAsync(db, rules, nowUtc, ctx, ct);

        // —— PRD v3 R10-5：归档系统告警（心跳中断/扫描停滞/复核失败率/任务失败率/存储不可用/打开错误率）——
        await EvaluateArchiveAsync(db, rules, nowUtc, ctx, ct);

        // —— Disk Free / CPU / Memory ——
        if (rules.ContainsKey("DISK_FREE") || rules.ContainsKey("CPU_HIGH") || rules.ContainsKey("MEMORY_LOW")
            || rules.ContainsKey("ASPNET_REQUESTS_QUEUED") || rules.ContainsKey("WFE_DISK_LATENCY")
            || rules.ContainsKey("NIC_UTILIZATION") || rules.ContainsKey("REQUESTS_REJECTED"))
        {
            var latestPerf = await db.ServerPerfs
                .GroupBy(p => p.ServerId)
                .Select(g => g.OrderByDescending(x => x.CollectTime).First())
                .ToListAsync(ct);
            var latestDetails = await db.ServerPerfDetails
                .GroupBy(p => p.ServerId)
                .Select(g => g.OrderByDescending(x => x.CollectTime).First())
                .ToListAsync(ct);
            var detailByServer = latestDetails.ToDictionary(x => x.ServerId);
            foreach (var perf in latestPerf)
            {
                var srv = await db.ServerNodes.FindAsync(new object[] { perf.ServerId }, ct);
                if (rules.TryGetValue("DISK_FREE", out var dr))
                    await EvaluateAsync(db, dr, _engine.EvaluateLevel(Def(dr), (double)perf.DiskFreePercentMin), "Server", perf.ServerId, srv?.ServerName, $"{perf.DiskFreePercentMin}%", nowUtc, ctx, ct);
                if (rules.TryGetValue("CPU_HIGH", out var cr))
                    await EvaluateAsync(db, cr, _engine.EvaluateLevel(Def(cr), (double)perf.CpuPercent), "Server", perf.ServerId, srv?.ServerName, $"{perf.CpuPercent}%", nowUtc, ctx, ct);
                if (rules.TryGetValue("MEMORY_LOW", out var mr))
                    await EvaluateAsync(db, mr, _engine.EvaluateLevel(Def(mr), (double)perf.MemoryAvailablePercent), "Server", perf.ServerId, srv?.ServerName, $"{perf.MemoryAvailablePercent}%", nowUtc, ctx, ct);
                if (rules.TryGetValue("ASPNET_REQUESTS_QUEUED", out var qr))
                    await EvaluateAsync(db, qr, _engine.EvaluateLevel(Def(qr), perf.AspnetRequestsQueued), "Server", perf.ServerId, srv?.ServerName, $"{perf.AspnetRequestsQueued} 个排队请求", nowUtc, ctx, ct);
                if (!detailByServer.TryGetValue(perf.ServerId, out var detail)) continue;
                if (rules.TryGetValue("WFE_DISK_LATENCY", out var diskLatencyRule) &&
                    (detail.DiskReadLatencyMs.HasValue || detail.DiskWriteLatencyMs.HasValue))
                {
                    var latency = Math.Max(
                        (double)(detail.DiskReadLatencyMs ?? 0),
                        (double)(detail.DiskWriteLatencyMs ?? 0));
                    await EvaluateAsync(db, diskLatencyRule, _engine.EvaluateLevel(Def(diskLatencyRule), latency),
                        "Server", perf.ServerId, srv?.ServerName, $"{latency:F1} ms", nowUtc, ctx, ct);
                }
                if (rules.TryGetValue("NIC_UTILIZATION", out var nicRule) && detail.NicUtilizationPercent.HasValue)
                {
                    var nic = (double)detail.NicUtilizationPercent.Value;
                    await EvaluateAsync(db, nicRule, _engine.EvaluateLevel(Def(nicRule), nic),
                        "Server", perf.ServerId, srv?.ServerName, $"{nic:F1}%", nowUtc, ctx, ct);
                }
                if (rules.TryGetValue("REQUESTS_REJECTED", out var rejectedRule) &&
                    detail.AspnetRequestsRejectedDelta.HasValue)
                {
                    var rejected = detail.AspnetRequestsRejectedDelta.Value;
                    await EvaluateAsync(db, rejectedRule, _engine.EvaluateLevel(Def(rejectedRule), rejected),
                        "Server", perf.ServerId, srv?.ServerName, $"{rejected} 个拒绝请求", nowUtc, ctx, ct);
                }
            }
        }

        if (rules.TryGetValue("SQL_CPU_HIGH", out var sqlCpuRule))
        {
            var latestSqlPerf = await db.SqlPerfs
                .GroupBy(x => x.SqlServerId)
                .Select(g => g.OrderByDescending(x => x.CollectTime).First())
                .ToListAsync(ct);
            var sqlServerIds = latestSqlPerf.Select(x => x.SqlServerId).Distinct().ToList();
            var sqlServerNames = await db.ServerNodes.AsNoTracking()
                .Where(x => sqlServerIds.Contains(x.Id))
                .ToDictionaryAsync(x => x.Id, x => x.ServerName, ct);
            foreach (var sample in latestSqlPerf.Where(x => x.CpuPercent.HasValue))
            {
                var cpu = (double)sample.CpuPercent!.Value;
                var serverName = sqlServerNames.GetValueOrDefault(sample.SqlServerId, $"SQL-{sample.SqlServerId}");
                await EvaluateAsync(db, sqlCpuRule, _engine.EvaluateLevel(Def(sqlCpuRule), cpu),
                    "SQL", sample.SqlServerId, serverName, $"{cpu:F1}%", nowUtc, ctx, ct);
            }
        }

        if (rules.TryGetValue("PROCESS_CPU_HIGH", out var processCpuRule))
        {
            var since = nowUtc.AddMinutes(-10);
            var snapshots = await db.ProcessForensicsSnapshots.AsNoTracking()
                .Where(x => x.CollectTime >= since && x.PrimaryCpuPercent.HasValue)
                .GroupBy(x => x.ServerId)
                .Select(g => g.OrderByDescending(x => x.CollectTime).First())
                .ToListAsync(ct);
            foreach (var snapshot in snapshots)
            {
                var name = snapshot.PrimaryProcessName ?? $"PID-{snapshot.PrimaryProcessId}";
                await EvaluateAsync(db, processCpuRule,
                    _engine.EvaluateLevel(Def(processCpuRule), (double)snapshot.PrimaryCpuPercent!.Value),
                    "Server", snapshot.ServerId,
                    $"{name} ({snapshot.PrimaryProcessId})",
                    $"{snapshot.PrimaryCpuPercent:F1}%", nowUtc, ctx, ct);
            }
        }

        // —— 恢复扫描：本周期未被触达但仍激活的状态，按"无突破"推进恢复确认 ——
        await RecoverUntouchedAsync(db, rules, nowUtc, ctx, ct);

        await db.SaveChangesAsync(ct);

        // —— 发通知（含恢复通知）——
        if (OnNewAlert != null)
        {
            foreach (var n in ctx.Notifications)
            {
                try { await OnNewAlert(n, ct); }
                catch (Exception ex)
                {
                    Logger?.LogError(ex, "预警通知发送失败：{RuleCode} {ObjectName}", n.RuleCode, n.ObjectName);
                }
            }
        }

        return ctx.Raised;
    }

    /// <summary>统一评估入口：跑状态机 → 落 AlertEvent → 维护窗口判定 → 入通知队列。breach 为 null 表示当前无突破。</summary>
    /// <summary>
    /// 取"某类请求"自己的最新 5 分钟桶，并判断是否仍然新鲜。
    /// 陈旧阈值 30 分钟：超过就说明这类流量已经停了，不能拿旧数据当现状报警。
    /// </summary>
    private const int StaleDataMinutes = 30;

    // 注意：这里的 requestTypes 必须是 List<string>，**不能是数组**——
    // .NET 10 编译器会把「数组.Contains(x)」解析成 MemoryExtensions.Contains(ReadOnlySpan<T>, T)，
    // EF Core 在参数提取阶段翻译不了该重载，直接抛
    //   TypeLoadException: GenericArguments[1], 'System.ReadOnlySpan`1[System.String]' violates the constraint
    // 现场表现（2026-09-23 凌晨）：Worker 的「预警评估」每轮都失败（事件日志里只有"任务 预警评估 执行失败"），
    // 所有规则停摆。同款修复在 ArchiveCandidateScanJob / ArchiveService 里已有先例。
    private async Task<(bool Fresh, DateTime? Bucket)> LatestBucketAsync(MonitoringDbContext db, List<string> requestTypes,
        DateTime nowUtc, CancellationToken ct)
    {
        var bucket = await db.Request5minSummaries.AsNoTracking()
            .Where(r => requestTypes.Contains(r.RequestType))
            .MaxAsync(r => (DateTime?)r.BucketStart, ct);
        var fresh = bucket.HasValue && nowUtc - bucket.Value <= TimeSpan.FromMinutes(StaleDataMinutes);
        return (fresh, bucket);
    }

    /// <summary>
    /// 数据陈旧时的收敛：本轮不产生新告警（breach=null），但把该规则+对象类型下**已有的运行时状态**
    /// 推进一轮"正常"，让历史告警按 recovery_periods 自动恢复，而不是永远挂着。
    /// </summary>
    private async Task ResolveStaleAsync(MonitoringDbContext db, AlertRule rule, string objectType,
        DateTime? lastBucket, DateTime nowUtc, EvalContext ctx, CancellationToken ct)
    {
        var note = lastBucket.HasValue
            ? $"数据陈旧：{rule.RuleCode} 最新数据桶 {lastBucket.Value:yyyy-MM-dd HH:mm}，本轮不评估新告警（并收敛历史告警）"
            : $"无数据：{rule.RuleCode} 未采集到该类流量，本轮不评估新告警（并收敛历史告警）";
        await ResolveWithNoteAsync(db, rule, objectType, note, nowUtc, ctx, ct);
    }

    /// <summary>
    /// "本轮不评估新告警，但把该规则+对象类型下已有的运行时状态推进一轮正常"的通用实现。
    /// 用于数据陈旧 / 基线样本不足 / 无流量等场景：既不误报，也不让历史告警永远挂着。
    /// </summary>
    private async Task ResolveWithNoteAsync(MonitoringDbContext db, AlertRule rule, string objectType,
        string note, DateTime nowUtc, EvalContext ctx, CancellationToken ct)
    {
        var states = await db.AlertRuntimeStates.AsNoTracking()
            .Where(s => s.RuleId == rule.Id && s.ObjectType == objectType)
            .Select(s => s.ObjectId).ToListAsync(ct);
        if (states.Count == 0) return;
        Logger?.LogInformation("{Note}", note);
        foreach (var objectId in states)
            await EvaluateAsync(db, rule, null, objectType, objectId, null, note, nowUtc, ctx, ct);
    }

    /// <summary>
    /// 事件日志类规则求值（现场缺口补齐，2026-09-22）：
    ///   · HEALTH_CRITICAL  ：窗口内出现 Health Analyzer 相关事件（SP 健康分析器的报告/告警）
    ///   · TIMER_JOB_FAILED ：窗口内出现计时器作业执行失败（SP 报文形态 "The Execute method of job definition …"）
    /// 两者都按**机器**分组计数，走同一套 预警状态机（持续时间/静默/恢复确认/维护窗口）。
    /// 窗口取规则自身的 DurationMinutes（默认 1 分钟），与"每分钟评估一次"的节拍一致。
    /// </summary>
    private async Task EvaluateEventLogRulesAsync(MonitoringDbContext db, Dictionary<string, AlertRule> rules,
        DateTime nowUtc, EvalContext ctx, CancellationToken ct)
    {
        async Task EvalGroupAsync(AlertRule rule, string marker, string label)
        {
            var minutes = Math.Max(1, rule.DurationMinutes);
            var window = nowUtc.AddMinutes(-minutes);
            var counts = (await db.EventLogRaws.AsNoTracking()
                .Where(e => e.TimeCreated >= window && e.Message != null && e.Message.Contains(marker))
                .GroupBy(e => e.MachineName)
                .Select(g => new { Machine = g.Key, Count = g.Count() })
                .ToListAsync(ct))
                .ToDictionary(g => g.Machine ?? string.Empty, g => g.Count, StringComparer.OrdinalIgnoreCase);

            // 对象身份用 server_node.id（**不能传 null**）：传 null 时所有机器共享同一条运行时状态，
            // 现场实测（2026-09-23）预警只挂在"第一台机器"上，而且第二台机器的失败会被去重吞掉。
            var nodes = await db.ServerNodes.AsNoTracking()
                .Where(s => s.MachineName != null)
                .Select(s => new { s.Id, s.MachineName })
                .ToListAsync(ct);
            var nodeByName = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            foreach (var n in nodes) if (!string.IsNullOrWhiteSpace(n.MachineName)) nodeByName[n.MachineName!] = n.Id;

            // 已评估过的对象要一起参与本轮（含"本轮 0 条"）：计数型规则在"没有事件"时必须显式评估 0，
            // 否则告警永远不会自动恢复（现场：Timer Job 告警在作业恢复后仍会一直挂着）。
            var knownMachines = (await db.AlertRuntimeStates.AsNoTracking()
                .Where(s => s.RuleId == rule.Id && s.ObjectType == "Server")
                .Select(s => s.ObjectId).ToListAsync(ct))
                .Where(id => id.HasValue)
                .Select(id => nodes.FirstOrDefault(n => n.Id == id!.Value)?.MachineName)
                .Where(m => !string.IsNullOrWhiteSpace(m))
                .Select(m => m!)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var m in counts.Keys) if (!string.IsNullOrWhiteSpace(m)) knownMachines.Add(m);

            foreach (var machine in knownMachines)
            {
                var count = counts.TryGetValue(machine, out var c) ? c : 0;
                nodeByName.TryGetValue(machine, out var nodeId);
                await EvaluateAsync(db, rule, _engine.EvaluateLevel(Def(rule), count), "Server",
                    nodeId == 0 ? (long?)null : nodeId, machine,
                    $"{count} 条/{minutes} 分钟（{label}）", nowUtc, ctx, ct);
            }
        }

        if (rules.TryGetValue("HEALTH_CRITICAL", out var healthRule))
            await EvalGroupAsync(healthRule, "Health Analyzer", "Health Analyzer");
        if (rules.TryGetValue("TIMER_JOB_FAILED", out var timerRule))
            await EvalGroupAsync(timerRule, "Execute method of job definition", "计时器作业执行失败");
    }

    private async Task EvaluateAsync(MonitoringDbContext db, AlertRule rule, AlertLevel? breach,
        string objectType, long? objectId, string? objectName, string display, DateTime nowUtc, EvalContext ctx, CancellationToken ct)
    {
        // 同键去重：同一评估轮内 (rule,type,objectId) 相同只评估一次。objectId 为 NULL 的未映射对象
        // （如 content database 未映射的站点）共享同一键，若每个对象都插入会触发
        // ix_alert_runtime_state_rule_object 唯一索引冲突、整轮评估失败（2026-08-07 金丝雀实测：
        // 该冲突被 SafeRun 静默吞掉导致 6-15 后预警全部停止）。
        if (ctx.WasTouched(rule.Id, objectType, objectId)) return;
        ctx.Touch(rule.Id, objectType, objectId);

        var entity = await db.AlertRuntimeStates.FirstOrDefaultAsync(
            s => s.RuleId == rule.Id && s.ObjectType == objectType && s.ObjectId == objectId, ct);
        if (entity == null)
        {
            entity = new AlertRuntimeStateEntity { RuleId = rule.Id, ObjectType = objectType, ObjectId = objectId };
            db.AlertRuntimeStates.Add(entity);
        }

        var state = ToState(entity);
        var result = _engine.Update(Def(rule), breach, nowUtc, state);
        WriteState(entity, state, nowUtc);

        // 维护窗口 或 抑制（离线服务器的派生指标告警，根因是 Agent 离线而非指标本身）→ 不通知
        var suppressed = ctx.IsInMaintenance(objectType, objectId, nowUtc)
            || (objectType == "Server" && rule.RuleCode != "AGENT_OFFLINE" && ctx.IsServerInhibited(objectId));
        var inMaint = suppressed;
        var threshold = (result.Level == AlertLevel.Red ? rule.RedThreshold : rule.YellowThreshold)?.ToString();

        switch (result.Decision)
        {
            case AlertDecision.Triggered:
            {
                var (evt, isNew) = await EnsureEventAsync(db, rule, result.Level!.Value, objectType, objectId, objectName, display, threshold, nowUtc, ct);
                if (isNew) ctx.Raised++;
                if (result.ShouldNotify && !inMaint)
                    ctx.Notifications.Add(BuildNotification(rule, result.Level!.Value, objectType, objectName, display, threshold, evt.FirstTriggeredAt, nowUtc, evt.Summary, isRecovery: false));
                break;
            }
            case AlertDecision.ReNotified:
            {
                var (evt, _) = await EnsureEventAsync(db, rule, result.Level!.Value, objectType, objectId, objectName, display, threshold, nowUtc, ct);
                if (result.ShouldNotify && !inMaint)
                    ctx.Notifications.Add(BuildNotification(rule, result.Level!.Value, objectType, objectName, display, threshold, evt.FirstTriggeredAt, nowUtc, evt.Summary, isRecovery: false));
                break;
            }
            case AlertDecision.Resolved:
            {
                var evt = await ResolveEventAsync(db, rule.Id, objectType, objectId, nowUtc, ct);
                if (evt != null && !inMaint)
                    ctx.Notifications.Add(BuildNotification(rule, AlertLevel.Yellow, objectType, objectName, display, threshold, evt.FirstTriggeredAt, nowUtc, $"{rule.RuleName} 已恢复正常", isRecovery: true));
                break;
            }
            default:
                // Pending / Suppressed / NoChange：更新现有事件的当前值，不通知
                await UpdateEventValueAsync(db, rule.Id, objectType, objectId, display, nowUtc, ct);
                break;
        }
    }

    /// <summary>恢复扫描：跑完所有指标后，对仍激活但本周期未评估到的状态喂入 null 突破推进恢复。</summary>
    private async Task RecoverUntouchedAsync(MonitoringDbContext db, Dictionary<string, AlertRule> rules,
        DateTime nowUtc, EvalContext ctx, CancellationToken ct)
    {
        var rulesById = rules.Values.ToDictionary(r => r.Id);
        var active = await db.AlertRuntimeStates.Where(s => s.ActiveLevel != null).ToListAsync(ct);
        foreach (var entity in active)
        {
            if (ctx.WasTouched(entity.RuleId, entity.ObjectType, entity.ObjectId)) continue;
            if (!rulesById.TryGetValue(entity.RuleId, out var rule)) continue;

            var state = ToState(entity);
            var result = _engine.Update(Def(rule), null, nowUtc, state);
            WriteState(entity, state, nowUtc);

            if (result.Decision == AlertDecision.Resolved)
            {
                var evt = await ResolveEventAsync(db, rule.Id, entity.ObjectType, entity.ObjectId, nowUtc, ct);
                if (evt != null && !ctx.IsInMaintenance(entity.ObjectType, entity.ObjectId, nowUtc))
                    ctx.Notifications.Add(BuildNotification(rule, AlertLevel.Yellow, entity.ObjectType, evt.ObjectName, evt.CurrentValue ?? "", null, evt.FirstTriggeredAt, nowUtc, $"{rule.RuleName} 已恢复正常", isRecovery: true));
            }
        }
    }

    private async Task EvaluateIisConnectionBaselineAsync(MonitoringDbContext db, Dictionary<string, AlertRule> rules,
        DateTime nowUtc, EvalContext ctx, CancellationToken ct)
    {
        if (!rules.TryGetValue("IIS_CONN_BASELINE", out var rule)) return;
        var baselines = await LoadBaselinesAsync(db, "iis_current_connections", nowUtc, ct);
        // 现场缺陷（2026-09-23）：基线类规则在"当前时段没有足够样本"时直接 return —— 规则页显示
        // enabled=True，实际一整轮都不评估（实测 PAGE_REQ_BASELINE 的 last_evaluated_at 停在 2 天前）。
        // 与 PAGE_P95_SLOW 同样的修法：不拿缺失的基线报警，但**显式评估一次"正常"**，
        // 让状态机推进（历史告警能收敛），并留下原因，避免"看起来在跑，其实死着"。
        if (baselines.Count == 0)
        {
            await ResolveWithNoteAsync(db, rule, "Server",
                $"基线样本不足：iis_current_connections 在周{(int)nowUtc.DayOfWeek} {nowUtc.Hour}:00 时段无有效基线，本轮不评估（并收敛历史告警）",
                nowUtc, ctx, ct);
            return;
        }

        var latestPerf = await db.ServerPerfs
            .GroupBy(p => p.ServerId).Select(g => g.OrderByDescending(x => x.CollectTime).First()).ToListAsync(ct);
        foreach (var perf in latestPerf)
        {
            if (!baselines.TryGetValue($"Server:{perf.ServerId}", out var baseline))
            {
                var nm = (await db.ServerNodes.FindAsync(new object[] { perf.ServerId }, ct))?.ServerName;
                await EvaluateAsync(db, rule, null, "Server", perf.ServerId, nm,
                    "该服务器在当前时段无基线样本（本轮不评估）", nowUtc, ctx, ct);
                continue;
            }
            var name = (await db.ServerNodes.FindAsync(new object[] { perf.ServerId }, ct))?.ServerName;
            await EvaluateBaselineAsync(db, rule, perf.IisCurrentConnections, baseline, "Server", perf.ServerId, name, nowUtc, ctx, ct);
        }
    }

    private async Task EvaluateIisHealthAsync(MonitoringDbContext db, Dictionary<string, AlertRule> rules,
        DateTime nowUtc, EvalContext ctx, CancellationToken ct)
    {
        if (!rules.ContainsKey("API_P95_SLOW") && !rules.ContainsKey("HTTP_5XX_RATE") && !rules.ContainsKey("HTTP_503"))
            return;

        var latestBucket = await db.Request5minSummaries.MaxAsync(x => (DateTime?)x.BucketStart, ct);
        if (latestBucket is null)
        {
            if (rules.TryGetValue("API_P95_SLOW", out var r1)) await ResolveStaleAsync(db, r1, "Site", null, nowUtc, ctx, ct);
            if (rules.TryGetValue("HTTP_5XX_RATE", out var r2)) await ResolveStaleAsync(db, r2, "Site", null, nowUtc, ctx, ct);
            if (rules.TryGetValue("HTTP_503", out var r3)) await ResolveStaleAsync(db, r3, "Site", null, nowUtc, ctx, ct);
            return;
        }
        // 整体 IIS 汇总数据陈旧（>30 分钟）→ 不拿旧数据报警，并收敛这三条规则的历史告警
        if (nowUtc - latestBucket.Value > TimeSpan.FromMinutes(StaleDataMinutes))
        {
            if (rules.TryGetValue("API_P95_SLOW", out var s1)) await ResolveStaleAsync(db, s1, "Site", latestBucket, nowUtc, ctx, ct);
            if (rules.TryGetValue("HTTP_5XX_RATE", out var s2)) await ResolveStaleAsync(db, s2, "Site", latestBucket, nowUtc, ctx, ct);
            if (rules.TryGetValue("HTTP_503", out var s3)) await ResolveStaleAsync(db, s3, "Site", latestBucket, nowUtc, ctx, ct);
            return;
        }
        // API P95 用"API 类请求自己的最新桶"（与页面规则同样的修法：不能被无关类型的新桶挤掉评估）
        var (apiFresh, apiBucket) = await LatestBucketAsync(db,
            new List<string> { "RestApi", "CsomApi", "SoapService" }, nowUtc, ct);
        var apiRows = apiBucket.HasValue && apiFresh
            ? await db.Request5minSummaries.Where(x => x.BucketStart == apiBucket.Value).ToListAsync(ct)
            : new List<Monitoring.Infrastructure.Entities.Request5minSummary>();
        // 含 SiteCollectionId 为 NULL 的行（未映射站点/根路径流量）：按"未映射站点"组评估，
        // 否则站点映射缺失时服务器级 503/5xx/P95 异常会被静默吞掉（2026-08-07 金丝雀实测发现）。
        var rows = await db.Request5minSummaries
            .Where(x => x.BucketStart == latestBucket).ToListAsync(ct);
        foreach (var group in rows.GroupBy(x => x.SiteCollectionId))
        {
            var siteId = group.Key;
            var name = siteId.HasValue
                ? (await db.SiteCollections.FindAsync(new object[] { siteId.Value }, ct))?.Url
                : "(未映射站点)";
            var total = group.Sum(x => x.RequestCount);
            var errors5xx = group.Sum(x => x.Error5xxCount);
            var status503 = group.Sum(x => x.Status503Count);
            var ratio = total == 0 ? 0 : errors5xx / (double)total;
            var apiP95 = group.Where(x => x.RequestType is "RestApi" or "CsomApi" or "SoapService")
                .Select(x => x.P95Ms).DefaultIfEmpty(0).Max();

            if (rules.TryGetValue("API_P95_SLOW", out var apiRule))
            {
                // API 数据陈旧/缺失 → 不报警并收敛历史告警；否则用 API 自己那一桶的 P95
                var apiP95Value = apiRows.Where(x => x.SiteCollectionId == siteId && x.RequestType is "RestApi" or "CsomApi" or "SoapService")
                    .Select(x => x.P95Ms).DefaultIfEmpty(0).Max();
                await EvaluateAsync(db, apiRule, apiRows.Count > 0 ? _engine.EvaluateLevel(Def(apiRule), apiP95Value) : null,
                    "Site", siteId, name, apiRows.Count > 0 ? $"P95 {apiP95Value}ms" : "无 API 流量（本轮不评估）", nowUtc, ctx, ct);
            }
            if (rules.TryGetValue("HTTP_5XX_RATE", out var rateRule))
                await EvaluateAsync(db, rateRule, _engine.EvaluateLevel(Def(rateRule), ratio), "Site", siteId, name,
                    $"{ratio:P2}（{errors5xx}/{total}）", nowUtc, ctx, ct);
            if (rules.TryGetValue("HTTP_503", out var statusRule))
                await EvaluateAsync(db, statusRule, _engine.EvaluateLevel(Def(statusRule), status503), "Site", siteId, name,
                    $"{status503} 次/5分钟", nowUtc, ctx, ct);
        }
    }

    private async Task EvaluateUserActivityAsync(MonitoringDbContext db, Dictionary<string, AlertRule> rules,
        DateTime nowUtc, EvalContext ctx, CancellationToken ct)
    {
        if (!rules.ContainsKey("WEBDAV_BULK") && !rules.ContainsKey("BULK_WRITE") &&
            !rules.ContainsKey("AUTOMATION_BURST") && !rules.ContainsKey("BULK_DOWNLOAD_BYTES")) return;

        var rows = await db.IisUserActivities
            .Where(x => x.BucketStart >= nowUtc.AddMinutes(-10)).ToListAsync(ct);
        var siteNames = await db.SiteCollections.ToDictionaryAsync(x => x.Id, x => x.Url, ct);
        foreach (var group in rows.GroupBy(x => new { x.Username, x.SiteCollectionId, x.ClientFamily }))
        {
            var requests = group.Sum(x => x.RequestCount);
            var webDav = group.Sum(x => x.WebDavOperationCount);
            var writes = group.Sum(x => x.WriteOperationCount);
            var bytes = group.Sum(x => x.BytesSent);
            var isAutomation = group.Any(x => x.IsAutomation);
            var objectId = StableObjectId(group.Key.Username, group.Key.SiteCollectionId, group.Key.ClientFamily);
            var siteName = group.Key.SiteCollectionId.HasValue
                ? siteNames.GetValueOrDefault(group.Key.SiteCollectionId.Value, $"Site-{group.Key.SiteCollectionId}")
                : "未归属站点";
            var objectName = $"{group.Key.Username} @ {siteName} / {group.Key.ClientFamily}";

            if (rules.TryGetValue("WEBDAV_BULK", out var webDavRule))
                await EvaluateAsync(db, webDavRule, _engine.EvaluateLevel(Def(webDavRule), webDav), "UserActivity", objectId, objectName,
                    $"{webDav} 次/10分钟", nowUtc, ctx, ct);
            if (rules.TryGetValue("BULK_WRITE", out var writeRule))
                await EvaluateAsync(db, writeRule, _engine.EvaluateLevel(Def(writeRule), writes), "UserActivity", objectId, objectName,
                    $"{writes} 次/10分钟", nowUtc, ctx, ct);
            if (rules.TryGetValue("AUTOMATION_BURST", out var autoRule))
            {
                var value = isAutomation ? requests : 0;
                await EvaluateAsync(db, autoRule, _engine.EvaluateLevel(Def(autoRule), value), "UserActivity", objectId, objectName,
                    $"{value} 次/10分钟", nowUtc, ctx, ct);
            }
            if (rules.TryGetValue("BULK_DOWNLOAD_BYTES", out var bytesRule))
                await EvaluateAsync(db, bytesRule, _engine.EvaluateLevel(Def(bytesRule), bytes), "UserActivity", objectId, objectName,
                    $"{bytes / (1024d * 1024 * 1024):F1}GB/10分钟", nowUtc, ctx, ct);
        }
    }

    private static long StableObjectId(string username, long? siteCollectionId, string clientFamily)
    {
        using var sha = SHA256.Create();
        var hash = sha.ComputeHash(Encoding.UTF8.GetBytes($"{username}|{siteCollectionId}|{clientFamily}"));
        var value = BitConverter.ToInt64(hash, 0) & long.MaxValue;
        return value == 0 ? 1 : value;
    }

    private async Task EvaluatePageRequestBaselineAsync(MonitoringDbContext db, Dictionary<string, AlertRule> rules,
        DateTime nowUtc, EvalContext ctx, CancellationToken ct)
    {
        if (!rules.TryGetValue("PAGE_REQ_BASELINE", out var rule)) return;
        var baselines = await LoadBaselinesAsync(db, "page_request_count", nowUtc, ct);
        if (baselines.Count == 0)
        {
            await ResolveWithNoteAsync(db, rule, "Site",
                $"基线样本不足：page_request_count 在周{(int)nowUtc.DayOfWeek} {nowUtc.Hour}:00 时段无有效基线，本轮不评估（并收敛历史告警）",
                nowUtc, ctx, ct);
            return;
        }

        var latestBucket = await db.Request5minSummaries
            .Where(r => r.RequestType == "Page" && r.SiteCollectionId != null).MaxAsync(r => (DateTime?)r.BucketStart, ct);
        if (latestBucket is null)
        {
            await ResolveWithNoteAsync(db, rule, "Site", "无 Page 流量数据，本轮不评估（并收敛历史告警）", nowUtc, ctx, ct);
            return;
        }

        var bySite = await db.Request5minSummaries
            .Where(r => r.BucketStart == latestBucket && r.RequestType == "Page" && r.SiteCollectionId != null)
            .GroupBy(r => r.SiteCollectionId!.Value)
            .Select(g => new { SiteId = g.Key, Count = g.Sum(x => x.RequestCount) }).ToListAsync(ct);
        foreach (var s in bySite)
        {
            if (!baselines.TryGetValue($"Site:{s.SiteId}", out var baseline))
            {
                var nm = (await db.SiteCollections.FindAsync(new object[] { s.SiteId }, ct))?.Url;
                await EvaluateAsync(db, rule, null, "Site", s.SiteId, nm,
                    "该站点在当前时段无基线样本（本轮不评估）", nowUtc, ctx, ct);
                continue;
            }
            var name = (await db.SiteCollections.FindAsync(new object[] { s.SiteId }, ct))?.Url;
            await EvaluateBaselineAsync(db, rule, s.Count, baseline, "Site", s.SiteId, name, nowUtc, ctx, ct);
        }
    }

    private async Task EvaluateAgentOfflineAsync(MonitoringDbContext db, Dictionary<string, AlertRule> rules,
        DateTime nowUtc, EvalContext ctx, CancellationToken ct)
    {
        if (!rules.TryGetValue("AGENT_OFFLINE", out var rule)) return;
        var nodes = await db.ServerNodes
            .Where(s => s.LastHeartbeat != null && s.AgentId != null)
            .Select(s => new { s.Id, s.ServerName, s.AgentId, s.LastHeartbeat }).ToListAsync(ct);
        foreach (var n in nodes)
        {
            var silentMin = (nowUtc - n.LastHeartbeat!.Value).TotalMinutes;
            var level = _engine.EvaluateLevel(Def(rule), silentMin);
            if (level != null) ctx.InhibitServer(n.Id); // 离线服务器：抑制其派生指标告警
            var display = $"已 {silentMin:F0} 分钟无心跳（最近 {n.LastHeartbeat:yyyy-MM-dd HH:mm} UTC）";
            await EvaluateAsync(db, rule, level, "Server", n.Id, n.ServerName ?? n.AgentId, display, nowUtc, ctx, ct);
        }
    }

    /// <summary>
    /// PRD v3 R10-5：归档系统 6 类告警。数据全部来自中心库的归档表（Agent 心跳、扫描状态、复核结果、
    /// 任务结果、打开审计），不需要 Agent 额外上报；阈值口径见 BuiltInAlertRules。
    /// 低样本（复核 &lt; 20 行、任务 &lt; 10 个、打开 &lt; 20 次）时不评估，避免噪声误报。
    /// </summary>
    private async Task EvaluateArchiveAsync(MonitoringDbContext db, Dictionary<string, AlertRule> rules,
        DateTime nowUtc, EvalContext ctx, CancellationToken ct)
    {
        if (!rules.ContainsKey("ARCHIVE_AGENT_OFFLINE") && !rules.ContainsKey("ARCHIVE_SCAN_STALLED")
            && !rules.ContainsKey("ARCHIVE_REVIEW_REJECT_RATE") && !rules.ContainsKey("ARCHIVE_JOB_FAIL_RATE")
            && !rules.ContainsKey("ARCHIVE_STORAGE_UNAVAILABLE") && !rules.ContainsKey("ARCHIVE_OPEN_ERROR_RATE"))
            return;

        // 1) 归档 Agent 心跳中断：站点绑定时间与槽位心跳取最新
        if (rules.TryGetValue("ARCHIVE_AGENT_OFFLINE", out var hbRule))
        {
            var siteRows = await db.ArchiveAgentSites
                .Select(s => new { s.AgentId, s.MachineName, At = s.UpdatedAt }).ToListAsync(ct);
            var workerRows = await db.ArchiveAgentWorkers.Where(w => w.HeartbeatAt != null)
                .Select(w => new { w.AgentId, w.MachineName, At = w.HeartbeatAt!.Value }).ToListAsync(ct);
            foreach (var a in siteRows.Concat(workerRows)
                         .GroupBy(x => x.AgentId, StringComparer.OrdinalIgnoreCase)
                         .Select(g => new { AgentId = g.Key, MachineName = g.Select(x => x.MachineName).FirstOrDefault(m => m != null), Last = g.Max(x => x.At) }))
            {
                var silentMin = (nowUtc - a.Last).TotalMinutes;
                var name = string.IsNullOrWhiteSpace(a.MachineName) ? a.AgentId : $"{a.AgentId}（{a.MachineName}）";
                await EvaluateAsync(db, hbRule, _engine.EvaluateLevel(Def(hbRule), silentMin), "Archive",
                    StableObjectId(a.AgentId, null, "archive-agent"), name,
                    $"已 {silentMin:F0} 分钟无心跳（最近 {a.Last:yyyy-MM-dd HH:mm} UTC）", nowUtc, ctx, ct);
            }
        }

        // 2) 扫描停滞：状态 Running 且已运行超过阈值（水位未推进）
        if (rules.TryGetValue("ARCHIVE_SCAN_STALLED", out var scanRule))
        {
            var running = await db.ArchiveScanStates.Where(s => s.ScanStatus == "Running").ToListAsync(ct);
            // 现场缺陷（2026-09-22）：扫描状态表里可能留着**已停用策略**的残留 Running
            // （例如扫描进行到一半 Agent 被重启/策略被停用，run 状态没人收尾）。原实现照单全收地报警，
            // 结果 18 条永久红警全来自 enabled=False 的测试策略 —— 运维只能学会忽略红警。
            // 这里补两条：① 停用策略不再触发；② 显式按"正常"评估一次，让历史遗留的 Open 预警自动收敛（Resolved）。
            var runningPolicyIds = running.Select(s => s.PolicyId).Distinct().ToList();
            var enabledMap = (await db.ArchivePolicies
                    .Where(p => runningPolicyIds.Contains(p.Id))
                    .Select(p => new { p.Id, p.Enabled })
                    .ToListAsync(ct))
                .ToDictionary(p => p.Id, p => p.Enabled);
            // 现场缺陷（2026-09-23 审计）：没有任何 Running 扫描时直接遍历空集合 → 这条规则的
            // last_evaluated_at 长期不前（实测停在 7 小时前），26 条历史运行时状态也永远不推进。
            // 与其它规则同样的口径：没东西可报 = 这一轮按"正常"评估一次，让历史告警能收敛。
            if (running.Count == 0)
            {
                await ResolveWithNoteAsync(db, scanRule, "Archive",
                    "无 Running 状态的归档扫描，本轮不新增告警（并收敛历史告警）", nowUtc, ctx, ct);
            }
            foreach (var s in running)
            {
                var started = s.LastScanStartedUtc ?? s.WatermarkUtc ?? nowUtc;
                var mins = (nowUtc - started).TotalMinutes;
                // 找不到策略（被删）或已停用 → 不报警；用 null（正常）驱动状态机把历史预警收敛掉
                var enabled = !enabledMap.TryGetValue(s.PolicyId, out var flag) || flag;
                var breach = enabled ? _engine.EvaluateLevel(Def(scanRule), mins) : null;
                var display = enabled
                    ? $"扫描已运行 {mins:F0} 分钟（水位 {s.WatermarkUtc:yyyy-MM-dd HH:mm} UTC）"
                    : $"策略已停用/不存在（状态 {s.ScanStatus}，残留 {mins:F0} 分钟）";
                await EvaluateAsync(db, scanRule, breach, "Archive",
                    StableObjectId(s.SiteUrl, s.PolicyId, "archive-scan"), $"{s.SiteUrl}（策略 {s.PolicyId}）",
                    display, nowUtc, ctx, ct);
            }
        }

        // 3) 复核失败率（近 24 小时，样本 ≥ 20）
        if (rules.TryGetValue("ARCHIVE_REVIEW_REJECT_RATE", out var reviewRule))
        {
            var since = nowUtc.AddHours(-24);
            var stats = await db.ArchiveScanItems.Where(x => x.CreatedAt >= since)
                .GroupBy(x => x.ReviewStatus)
                .Select(g => new { Status = g.Key, Count = g.Count() }).ToListAsync(ct);
            var total = stats.Sum(x => x.Count);
            if (total >= 20)
            {
                var rejected = stats.Where(x => string.Equals(x.Status, "Rejected", StringComparison.OrdinalIgnoreCase)).Sum(x => x.Count);
                var ratio = rejected / (double)total;
                await EvaluateAsync(db, reviewRule, _engine.EvaluateLevel(Def(reviewRule), ratio), "Archive",
                    StableObjectId("archive-review", null, "24h"), "归档复核（近 24 小时）",
                    $"{ratio:P1}（{rejected}/{total} 被拒）", nowUtc, ctx, ct);
            }
            else
            {
                // 低样本不评估（避免噪声），但要留下"为什么没评估"的痕迹，否则从外部看就是规则停摆。
                Logger?.LogInformation("ARCHIVE_REVIEW_REJECT_RATE 低样本跳过：近 24 小时复核样本 {Total} 行（阈值 20）", total);
            }
        }

        // 4) 归档任务失败率（近 24 小时，已完成样本 ≥ 10）
        if (rules.TryGetValue("ARCHIVE_JOB_FAIL_RATE", out var jobRule))
        {
            var since = nowUtc.AddHours(-24);
            var rows = await db.ArchiveJobs
                .Where(j => (j.FinishedAt != null && j.FinishedAt >= since) || j.RequestedAt >= since)
                .Select(j => new { j.Status }).ToListAsync(ct);
            var done = rows.Count(r => string.Equals(r.Status, "Completed", StringComparison.OrdinalIgnoreCase)
                                    || string.Equals(r.Status, "Failed", StringComparison.OrdinalIgnoreCase));
            if (done >= 10)
            {
                var failed = rows.Count(r => string.Equals(r.Status, "Failed", StringComparison.OrdinalIgnoreCase));
                var ratio = failed / (double)done;
                await EvaluateAsync(db, jobRule, _engine.EvaluateLevel(Def(jobRule), ratio), "Archive",
                    StableObjectId("archive-jobs", null, "24h"), "归档任务（近 24 小时）",
                    $"{ratio:P1}（{failed}/{done} 失败）", nowUtc, ctx, ct);
            }
        }

        // 5) 归档存储不可用：近 1 小时"存储类"任务失败（含加密密钥缺失/后端不支持/不可写）
        if (rules.TryGetValue("ARCHIVE_STORAGE_UNAVAILABLE", out var storageRule))
        {
            var since = nowUtc.AddMinutes(-60);
            var failedJobs = await db.ArchiveJobs
                .Where(j => j.Status == "Failed" && j.FinishedAt != null && j.FinishedAt >= since && j.ErrorCode != null)
                .Select(j => new { j.ErrorCode, j.ErrorMessage }).ToListAsync(ct);
            var storageHits = failedJobs.Where(j => IsStorageError(j.ErrorCode!, j.ErrorMessage)).ToList();
            var display = storageHits.Count == 0
                ? "近 1 小时无存储类失败"
                : $"{storageHits.Count} 次存储类失败（最近：{storageHits[0].ErrorCode}）";
            await EvaluateAsync(db, storageRule, _engine.EvaluateLevel(Def(storageRule), storageHits.Count), "Archive",
                StableObjectId("archive-storage", null, "1h"), "归档存储（近 1 小时）", display, nowUtc, ctx, ct);
        }

        // 6) 打开错误率（近 1 小时，打开请求样本 ≥ 20）
        if (rules.TryGetValue("ARCHIVE_OPEN_ERROR_RATE", out var openRule))
        {
            var since = nowUtc.AddMinutes(-60);
            var stats = await db.ArchiveOpenAudits.Where(a => a.OccurredUtc >= since)
                .GroupBy(a => a.Result)
                .Select(g => new { Result = g.Key, Count = g.Count() }).ToListAsync(ct);
            var total = stats.Sum(x => x.Count);
            if (total >= 20)
            {
                // 现场（2026-09-23）：这条规则把 NotFound 也算失败，于是**验收脚本故意打的 404**
                // （R-DocPreviewServiceTest 第 4b 项：已删除的归档项必须如实 404）就被算成"打开失败"，
                // 报出 "15.0%（3/20 失败）" 却看不出是什么失败 —— 运维只能猜。
                // 计数口径保持不变（用户点到失效链接同样是问题），但把明细写进告警值：
                // 一眼能分清是"服务端错误"还是"失效链接/探针"。
                var notFound = stats.Where(x => string.Equals(x.Result, "NotFound", StringComparison.OrdinalIgnoreCase)).Sum(x => x.Count);
                var otherErrors = stats.Where(x => string.Equals(x.Result, "Error", StringComparison.OrdinalIgnoreCase)).Sum(x => x.Count);
                var errors = notFound + otherErrors;
                var ratio = errors / (double)total;
                await EvaluateAsync(db, openRule, _engine.EvaluateLevel(Def(openRule), ratio), "Archive",
                    StableObjectId("archive-open", null, "1h"), "归档打开（近 1 小时）",
                    $"{ratio:P1}（{errors}/{total} 失败：NotFound {notFound} / 其他错误 {otherErrors}）", nowUtc, ctx, ct);
            }
            else if (total == 0)
            {
                // 近 1 小时**一次打开都没有** → 没有可评的现状，按"正常"推进一轮并收敛历史告警，
                // 否则这条规则会长期停在最后一次评估时间上（审计工具实测 168 分钟不动）。
                await ResolveWithNoteAsync(db, openRule, "Archive",
                    "近 1 小时无归档打开请求，本轮不评估（并收敛历史告警）", nowUtc, ctx, ct);
            }
            else
            {
                // 有请求但样本不足 20：**不**推进状态（避免用噪声把真实的高失败率告警冲掉），只留原因。
                Logger?.LogInformation("ARCHIVE_OPEN_ERROR_RATE 低样本跳过：近 1 小时打开 {Total} 次（阈值 20）", total);
            }
        }
    }

    /// <summary>存储类失败识别：错误码前缀/关键字，或消息里出现存储/密钥字样。</summary>
    private static bool IsStorageError(string errorCode, string? message)
    {
        string[] prefixes = { "StorageBackendUnsupported", "StorageUnavailable", "StorageWriteFailed", "EncryptionKeyMissing", "DirectoryNotFound", "UnauthorizedAccess" };
        if (prefixes.Any(p => errorCode.StartsWith(p, StringComparison.OrdinalIgnoreCase))) return true;
        if (errorCode.Contains("Storage", StringComparison.OrdinalIgnoreCase)) return true;
        return message != null && (message.Contains("存储", StringComparison.Ordinal) || message.Contains("密钥", StringComparison.Ordinal));
    }

    /// <summary>AlwaysOn AG：最新批次中按库统计不健康（NOT_HEALTHY / NOT SYNCHRONIZING）副本数，达阈值即告警。</summary>
    private async Task EvaluateAgHealthAsync(MonitoringDbContext db, Dictionary<string, AlertRule> rules,
        DateTime nowUtc, EvalContext ctx, CancellationToken ct)
    {
        if (!rules.TryGetValue("SQL_AG_UNHEALTHY", out var rule)) return;
        var latest = await db.SqlAgReplicas.MaxAsync(x => (DateTime?)x.CollectTime, ct);
        if (latest is null) return;

        var rows = await db.SqlAgReplicas.Where(x => x.CollectTime == latest).ToListAsync(ct);
        var byDb = rows.GroupBy(x => x.DatabaseName ?? "(unknown)");
        foreach (var g in byDb)
        {
            var unhealthy = g.Count(x =>
                string.Equals(x.SynchronizationHealth, "NOT_HEALTHY", StringComparison.OrdinalIgnoreCase)
                || string.Equals(x.SynchronizationState, "NOT SYNCHRONIZING", StringComparison.OrdinalIgnoreCase));
            var dbId = await db.ContentDatabases.Where(c => c.DbName == g.Key).Select(c => (long?)c.Id).FirstOrDefaultAsync(ct);
            var level = _engine.EvaluateLevel(Def(rule), unhealthy);
            var maxRedo = g.Max(x => x.RedoQueueKb);
            var display = $"{unhealthy} 个不健康副本（最大 redo 队列 {maxRedo}KB）";
            await EvaluateAsync(db, rule, level, "DB", dbId, g.Key, display, nowUtc, ctx, ct);
        }
    }

    /// <summary>基线类：当前值 / 同时段中位数 = 倍数，倍数过阈值即突破。基线规则阈值字段语义为倍数。</summary>
    private async Task EvaluateBaselineAsync(MonitoringDbContext db, AlertRule rule, double currentValue,
        MetricBaseline baseline, string objectType, long? objectId, string? objectName, DateTime nowUtc, EvalContext ctx, CancellationToken ct)
    {
        var median = (double)baseline.Median;
        var multiple = median > 0 ? currentValue / median : 0;
        var level = _engine.EvaluateLevel(Def(rule), multiple);
        var display = $"{currentValue:F0}（同时段基线 {median:F0} 的 {multiple:F1} 倍）";
        await EvaluateAsync(db, rule, level, objectType, objectId, objectName, display, nowUtc, ctx, ct);
    }

    // —— AlertEvent 落库辅助 ——

    private static async Task<(AlertEvent evt, bool isNew)> EnsureEventAsync(MonitoringDbContext db, AlertRule rule, AlertLevel level,
        string objectType, long? objectId, string? objectName, string display, string? threshold, DateTime nowUtc, CancellationToken ct)
    {
        var levelStr = level.ToString();
        var existing = await db.AlertEvents.FirstOrDefaultAsync(a =>
            a.RuleId == rule.Id && a.ObjectType == objectType && a.ObjectId == objectId
            && a.Status != "Closed" && a.Status != "Resolved", ct);

        if (existing != null)
        {
            existing.AlertLevel = levelStr;
            existing.CurrentValue = display;
            existing.LastTriggeredAt = nowUtc;
            existing.Summary = $"{rule.RuleName}：{display}";
            return (existing, false);
        }

        var evt = new AlertEvent
        {
            RuleId = rule.Id, AlertLevel = levelStr, ObjectType = objectType, ObjectId = objectId, ObjectName = objectName,
            CurrentValue = display, ThresholdValue = threshold, FirstTriggeredAt = nowUtc, LastTriggeredAt = nowUtc,
            Status = "Open", Summary = $"{rule.RuleName}：{display}"
        };
        db.AlertEvents.Add(evt);
        return (evt, true);
    }

    private static async Task<AlertEvent?> ResolveEventAsync(MonitoringDbContext db, long ruleId, string objectType, long? objectId, DateTime nowUtc, CancellationToken ct)
    {
        var existing = await db.AlertEvents.FirstOrDefaultAsync(a =>
            a.RuleId == ruleId && a.ObjectType == objectType && a.ObjectId == objectId
            && a.Status != "Closed" && a.Status != "Resolved", ct);
        if (existing == null) return null;
        existing.Status = "Resolved";
        existing.ResolvedAt = nowUtc;
        existing.LastTriggeredAt = nowUtc;
        return existing;
    }

    private static async Task UpdateEventValueAsync(MonitoringDbContext db, long ruleId, string objectType, long? objectId, string display, DateTime nowUtc, CancellationToken ct)
    {
        var existing = await db.AlertEvents.FirstOrDefaultAsync(a =>
            a.RuleId == ruleId && a.ObjectType == objectType && a.ObjectId == objectId
            && a.Status != "Closed" && a.Status != "Resolved", ct);
        if (existing != null) { existing.CurrentValue = display; existing.LastTriggeredAt = nowUtc; }
    }

    private static AlertNotification BuildNotification(AlertRule rule, AlertLevel level, string objectType, string? objectName,
        string display, string? threshold, DateTime firstTriggered, DateTime nowUtc, string? summary, bool isRecovery)
        => new()
        {
            RuleName = rule.RuleName, RuleCode = rule.RuleCode, Level = level, ObjectType = objectType, ObjectName = objectName,
            CurrentValue = display, Threshold = threshold, FirstTriggeredUtc = firstTriggered, LastTriggeredUtc = nowUtc,
            Summary = summary, IsRecovery = isRecovery
        };

    // —— 运行时状态映射 ——

    private static AlertRuntimeState ToState(AlertRuntimeStateEntity e) => new()
    {
        ConsecutiveBreachPeriods = e.ConsecutiveBreachPeriods,
        ConsecutiveNormalPeriods = e.ConsecutiveNormalPeriods,
        ActiveLevel = Enum.TryParse<AlertLevel>(e.ActiveLevel, out var lv) ? lv : null,
        Status = Enum.TryParse<AlertStatus>(e.Status, out var st) ? st : AlertStatus.Resolved,
        FirstTriggeredUtc = e.FirstTriggeredAt,
        LastNotifiedUtc = e.LastNotifiedAt
    };

    private static void WriteState(AlertRuntimeStateEntity e, AlertRuntimeState s, DateTime nowUtc)
    {
        e.ConsecutiveBreachPeriods = s.ConsecutiveBreachPeriods;
        e.ConsecutiveNormalPeriods = s.ConsecutiveNormalPeriods;
        e.ActiveLevel = s.ActiveLevel?.ToString();
        e.Status = s.Status.ToString();
        e.FirstTriggeredAt = s.FirstTriggeredUtc;
        e.LastNotifiedAt = s.LastNotifiedUtc;
        e.LastEvaluatedAt = nowUtc;
    }

    private static async Task<Dictionary<string, MetricBaseline>> LoadBaselinesAsync(
        MonitoringDbContext db, string metricName, DateTime nowUtc, CancellationToken ct)
    {
        var dow = (int)nowUtc.DayOfWeek;
        var hour = nowUtc.Hour;
        var rows = await db.MetricBaselines
            .Where(b => b.MetricName == metricName && b.DayOfWeek == dow && b.Hour == hour
                && b.SampleCount >= BaselineCalculator.MinimumSamplesForBaseline && b.Median > 0)
            .ToListAsync(ct);
        return rows.GroupBy(r => r.Scope).ToDictionary(g => g.Key, g => g.OrderByDescending(r => r.CalculatedAt).First());
    }

    private static AlertRuleDefinition Def(AlertRule r) => new()
    {
        RuleCode = r.RuleCode, RuleName = r.RuleName, MetricName = r.MetricName,
        Comparison = Enum.TryParse<ThresholdComparison>(r.Comparison, out var c) ? c : ThresholdComparison.GreaterThan,
        YellowThreshold = r.YellowThreshold, RedThreshold = r.RedThreshold,
        DurationMinutes = r.DurationMinutes, SilenceMinutes = r.SilenceMinutes, RecoveryPeriods = r.RecoveryPeriods, Enabled = r.Enabled
    };

    /// <summary>单次评估循环的上下文：通知队列、触达集合、维护窗口、新增计数。</summary>
    private sealed class EvalContext
    {
        private readonly List<MaintenanceWindow> _windows;
        private readonly HashSet<string> _touched = new();
        private readonly HashSet<long> _inhibitedServers = new();
        public List<AlertNotification> Notifications { get; } = new();
        public int Raised { get; set; }

        public EvalContext(List<MaintenanceWindow> windows) => _windows = windows;

        private static string Key(long ruleId, string objectType, long? objectId) => $"{ruleId}|{objectType}|{objectId}";
        public void Touch(long ruleId, string objectType, long? objectId) => _touched.Add(Key(ruleId, objectType, objectId));
        public bool WasTouched(long ruleId, string objectType, long? objectId) => _touched.Contains(Key(ruleId, objectType, objectId));

        public void InhibitServer(long serverId) => _inhibitedServers.Add(serverId);
        public bool IsServerInhibited(long? serverId) => serverId is long id && _inhibitedServers.Contains(id);

        public bool IsInMaintenance(string objectType, long? objectId, DateTime nowUtc)
            => _windows.Any(w => w.StartUtc <= nowUtc && w.EndUtc > nowUtc
                && (w.ScopeObjectType == null
                    || (w.ScopeObjectType == objectType && (w.ScopeObjectId == null || w.ScopeObjectId == objectId))));
    }
}
