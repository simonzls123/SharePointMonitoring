namespace Archive.Core;

/// <summary>归档项状态机。对应设计文档 29.12。</summary>
public enum ArchiveItemStatus
{
    Candidate,
    Approved,
    ArchivePending,
    Archiving,
    Archived,
    ArchiveFailed,
    RestoreRequested,
    Restoring,
    Restored,
    RestoreFailed,
    /// <summary>
    /// 保留期到期，等待人工/审批处置（DB 里就是 "Expired"）。2026-09-22 补齐：
    /// Worker 的 ArchiveExpiryJob 早就写这个状态，但枚举里没有，Agent 侧无法表达。
    /// </summary>
    Expired,
    /// <summary>
    /// 到期处置已执行（归档内容与占位都已删除）。不可逆，只有 SystemAdmin 显式 confirm=DELETE 才会到达。
    /// </summary>
    Disposed,
    Cancelled
}

/// <summary>任务类型。</summary>
public enum ArchiveJobType
{
    Archive,
    Restore
}

/// <summary>任务状态。</summary>
public enum ArchiveJobStatus
{
    Pending,
    Leased,
    Running,
    Completed,
    Failed,
    Cancelled
}

/// <summary>归档/还原结果码，用于审计与重试判定。</summary>
public enum ArchiveResultCode
{
    Ok,
    FileNotFound,
    FileChanged,
    FileLockedOrCheckedOut,
    ExcludedByPolicy,
    HashMismatch,
    ShortcutFailed,
    SourceDeleteFailed,
    StorageUnavailable,
    PermissionDenied,
    TargetConflict,
    AlreadyProcessed,
    /// <summary>
    /// 源文件本身就是"归档占位"（内容含 [SPS-ARCHIVED-V1] 魔术头）：绝不能再归档一次。
    /// 现场事故（2026-09-22）：扫描按扩展名把占位当普通文档命中，系统把自己的 500 字节空壳
    /// 又归档了一遍，产生"打开的是空壳"的脏数据。
    /// </summary>
    PlaceholderSource,
    /// <summary>中心进程没有真实 SharePoint 访问通道（本地模拟网关）：任务必须由服务器上的 Agent 执行，
    /// 这不是失败——前端应提示"已提交，等待 Agent"，而不是报错。</summary>
    CenterGatewayUnavailable,
    Unknown
}
