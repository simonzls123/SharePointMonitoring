namespace Archive.Core.Jobs;

/// <summary>
/// 归档/还原任务状态机。对应设计文档 29.12。
/// 校验状态转换合法性，任一非法转换抛出异常，避免静默跳过。
/// </summary>
public static class ArchiveStateMachine
{
    private static readonly Dictionary<ArchiveItemStatus, ArchiveItemStatus[]> Allowed = new()
    {
        [ArchiveItemStatus.Candidate] = new[] { ArchiveItemStatus.Approved, ArchiveItemStatus.ArchivePending, ArchiveItemStatus.Cancelled },
        [ArchiveItemStatus.Approved] = new[] { ArchiveItemStatus.ArchivePending, ArchiveItemStatus.Cancelled },
        [ArchiveItemStatus.ArchivePending] = new[] { ArchiveItemStatus.Archiving, ArchiveItemStatus.Cancelled },
        [ArchiveItemStatus.Archiving] = new[] { ArchiveItemStatus.Archived, ArchiveItemStatus.ArchiveFailed },
        [ArchiveItemStatus.ArchiveFailed] = new[] { ArchiveItemStatus.ArchivePending, ArchiveItemStatus.Cancelled },
        [ArchiveItemStatus.Archived] = new[] { ArchiveItemStatus.RestoreRequested },
        [ArchiveItemStatus.RestoreRequested] = new[] { ArchiveItemStatus.Restoring, ArchiveItemStatus.Cancelled },
        [ArchiveItemStatus.Restoring] = new[] { ArchiveItemStatus.Restored, ArchiveItemStatus.RestoreFailed },
        [ArchiveItemStatus.RestoreFailed] = new[] { ArchiveItemStatus.RestoreRequested, ArchiveItemStatus.Cancelled },
        [ArchiveItemStatus.Restored] = new[] { ArchiveItemStatus.RestoreRequested },
        [ArchiveItemStatus.Cancelled] = Array.Empty<ArchiveItemStatus>(),
    };

    public static bool CanTransition(ArchiveItemStatus from, ArchiveItemStatus to)
        => from == to || (Allowed.TryGetValue(from, out var next) && Array.IndexOf(next, to) >= 0);

    public static void EnsureTransition(ArchiveItemStatus from, ArchiveItemStatus to)
    {
        if (!CanTransition(from, to))
            throw new InvalidOperationException($"非法的归档状态转换：{from} -> {to}");
    }
}
