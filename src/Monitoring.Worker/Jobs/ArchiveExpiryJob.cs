using Archive.Core.Abstractions;
using Microsoft.EntityFrameworkCore;
using Monitoring.Infrastructure;
using Monitoring.Infrastructure.Entities;

namespace Monitoring.Worker.Jobs;

/// <summary>
/// 归档保留到期处置任务（对标 Enterprise Vault/Metalogix 的 disposition）。
/// 已到 ExpireAt 且无法务保全的归档项：
///   - 策略 DispositionAction = Delete：删除归档存储与占位、标记 Disposed；
///   - 否则：仅标记 Expired，等待人工/合规审批，绝不自动删除（合规默认）。
/// 全程写 archive_event 审计。
/// </summary>
public sealed class ArchiveExpiryJob
{
    private readonly IArchiveStorage? _storage;
    public ILogger? Logger { get; set; }

    public ArchiveExpiryJob(IArchiveStorage? storage = null) => _storage = storage;

    public async Task<int> RunAsync(MonitoringDbContext db, DateTime nowUtc, CancellationToken ct = default)
    {
        var expired = await (
            from i in db.ArchiveItems
            where i.Status == "Archived" && i.ExpireAt != null && i.ExpireAt <= nowUtc
                  && (i.LegalHoldUntil == null || i.LegalHoldUntil <= nowUtc)
            select i).Take(500).ToListAsync(ct);

        if (expired.Count == 0) return 0;

        // 预取相关策略的处置动作
        var policyIds = expired.Where(i => i.PolicyId != null).Select(i => i.PolicyId!.Value).Distinct().ToList();
        var dispositions = await db.ArchivePolicies.Where(p => policyIds.Contains(p.Id))
            .ToDictionaryAsync(p => p.Id, p => p.DispositionAction ?? "None", ct);

        var processed = 0;
        foreach (var item in expired)
        {
            // PRD v3 R12：到期处置**必须人工/审批确认后执行**，Worker 只做"标记到期 + 提示待处置"。
            // （此前 DispositionAction=Delete 会自动删归档，违反"不可逆动作需二次确认"的合规要求。）
            var action = item.PolicyId != null && dispositions.TryGetValue(item.PolicyId.Value, out var a) ? a : "None";
            item.Status = "Expired";
            var hint = string.Equals(action, "Delete", StringComparison.OrdinalIgnoreCase)
                ? "到期：策略为到期删除，等待处置审批（需显式确认后删除）"
                : "到期：等待处置审批";
            db.ArchiveEvents.Add(Evt(item.ArchiveId, "Expired", hint, nowUtc));
            processed++;
        }

        await db.SaveChangesAsync(ct);
        Logger?.LogInformation("归档到期处置 {Count} 项", processed);
        return processed;
    }

    private static ArchiveEvent Evt(string archiveId, string type, string msg, DateTime now)
        => new() { ArchiveId = archiveId, EventType = type, Actor = "Worker", Source = "Worker", Message = msg, CreatedAt = now };
}
