using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Monitoring.Domain.Enums;
using Monitoring.Domain.Notifications;
using Monitoring.Infrastructure;

namespace Monitoring.Worker.Jobs;

/// <summary>
/// 每日农场健康摘要邮件：红/黄未关闭预警、近 24h 新增/恢复、归档成效与待处置。
/// 通过事件邮件管道发送（Yellow 级，按收件人路由）；未启用/未配置时静默。
/// </summary>
public sealed class DailyDigestJob
{
    public ILogger? Logger { get; set; }

    public async Task RunAsync(MonitoringDbContext db, NotificationOptions defaults, DateTime nowUtc, CancellationToken ct = default)
    {
        var since = nowUtc.AddHours(-24);
        var redOpen = await db.AlertEvents.CountAsync(a => a.AlertLevel == "Red" && (a.Status == "Open" || a.Status == "Acknowledged"), ct);
        var yellowOpen = await db.AlertEvents.CountAsync(a => a.AlertLevel == "Yellow" && (a.Status == "Open" || a.Status == "Acknowledged"), ct);
        var new24 = await db.AlertEvents.CountAsync(a => a.FirstTriggeredAt >= since, ct);
        var resolved24 = await db.AlertEvents.CountAsync(a => a.ResolvedAt != null && a.ResolvedAt >= since, ct);
        var archivedTotal = await db.ArchiveItems.CountAsync(i => i.Status == "Archived", ct);
        var archived24 = await db.ArchiveItems.CountAsync(i => i.ArchivedAt != null && i.ArchivedAt >= since, ct);
        var failedNow = await db.ArchiveItems.CountAsync(i => i.Status == "ArchiveFailed" || i.Status == "RestoreFailed", ct);
        var expiredPending = await db.ArchiveItems.CountAsync(i => i.Status == "Expired", ct);

        var summary = $"红 {redOpen} / 黄 {yellowOpen} 未关闭预警；近 24h 新增 {new24}、恢复 {resolved24}";
        var detail =
            $"【预警】红 {redOpen}、黄 {yellowOpen} 未关闭；近 24h 新增 {new24}、恢复 {resolved24}。\n" +
            $"【归档】累计已归档 {archivedTotal} 项；近 24h 新增归档 {archived24} 项；当前失败 {failedNow} 项；到期待处置 {expiredPending} 项。\n" +
            $"（统计窗口：{since:yyyy-MM-dd HH:mm} ~ {nowUtc:yyyy-MM-dd HH:mm} UTC）";

        var note = EventNotifier.Event("DAILY_DIGEST", "每日农场健康摘要", AlertLevel.Yellow, "Digest", null, summary, nowUtc, detail);
        await EventNotifier.SendEventAsync(db, defaults, note, Logger, ct);
        Logger?.LogInformation("每日健康摘要已触发：{Summary}", summary);
    }
}
