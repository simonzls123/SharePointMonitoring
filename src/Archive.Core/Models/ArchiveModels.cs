namespace Archive.Core.Models;

/// <summary>还原冲突处理模式（设计文档 29.10）。</summary>
public enum ConflictMode
{
    /// <summary>原路径已有同名文件时，还原为 原文件名.restored-yyyyMMddHHmm。</summary>
    Rename,
    Overwrite,
    Fail
}

/// <summary>归档策略规格（候选扫描用）。对应设计文档 29.6 / archive_policy。</summary>
public sealed class ArchivePolicySpec
{
    public long PolicyId { get; set; }
    public string ScopeSiteUrl { get; set; } = string.Empty;
    public string FolderServerRelativeUrl { get; set; } = string.Empty;
    public string ListServerRelativeUrl { get; set; } = string.Empty;

    public int? LastModifiedDays { get; set; }
    public int? CreatedDays { get; set; }
    public long MinFileSizeBytes { get; set; }
    /// <summary>最大文件大小（字节，PRD v3 R1/R2）：0 = 不限。</summary>
    public long MaxFileSizeBytes { get; set; }
    public ISet<string> IncludeExtensions { get; set; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    public IList<string> ExcludePaths { get; set; } = new List<string>();

    /// <summary>排除 Record / Legal Hold / IRM / 签出 / 锁定 / 审批中文件。默认开启。</summary>
    public bool ExcludeProtected { get; set; } = true;

    /// <summary>
    /// 排除 SharePoint 系统路径（_catalogs/_layouts/Forms 表单页/临时锁文件等，见 SharePointSystemPathFilter）。
    /// 默认开启且属于硬保护：归档会删源，误归档系统文件会破坏站点。策略不可放开。
    /// </summary>
    public bool ExcludeSystemPaths { get; set; } = true;

    /// <summary>最近 N 天内修改/还原过的文件排除。</summary>
    public int RecentModifyGuardDays { get; set; } = 7;
}

/// <summary>归档候选。</summary>
public sealed class ArchiveCandidate
{
    public SharePointFileInfo File { get; set; } = new();
    public string Reason { get; set; } = string.Empty;
}

/// <summary>归档任务输入。</summary>
public sealed class ArchiveWorkItem
{
    public string ArchiveId { get; set; } = string.Empty;
    public string FarmId { get; set; } = string.Empty;
    public string SiteUrl { get; set; } = string.Empty;
    public string ServerRelativeUrl { get; set; } = string.Empty;
    public string ListServerRelativeUrl { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;

    /// <summary>下发任务时记录的修改时间/大小，执行前据此确认文件未变化。</summary>
    public DateTime ExpectedModifiedUtc { get; set; }
    public long ExpectedLength { get; set; }

    /// <summary>中心还原页基地址，用于生成占位快捷方式链接。</summary>
    public string RestoreUrlBase { get; set; } = "https://monitor.contoso.local/archive/restore";

    /// <summary>
    /// 占位快捷方式模式：RestorePage 指向自助还原页；OfficeOpen 指向归档内容直读 URL，
    /// 并对 Office 文件包装 ms-word/ms-excel/ms-powerpoint 协议。
    /// </summary>
    public string ShortcutMode { get; set; } = "RestorePage";

    /// <summary>占位模式（PRD v3 R8）：ReadOnlyProxy（保原名占位，默认）/ RecallOnly / RestorePage(旧版 .url)。</summary>
    public string PlaceholderMode { get; set; } = "ReadOnlyProxy";

    /// <summary>OfficeOpen 模式下的归档内容直读基址，例如 https://monitor/api/archive/open。</summary>
    public string? OpenUrlBase { get; set; }
}

/// <summary>还原任务输入。</summary>
public sealed class RestoreWorkItem
{
    public string ArchiveId { get; set; } = string.Empty;
    public string TargetSiteUrl { get; set; } = string.Empty;
    public string TargetServerRelativeUrl { get; set; } = string.Empty;
    public string RequestedByLogin { get; set; } = string.Empty;
    public ConflictMode ConflictMode { get; set; } = ConflictMode.Rename;

    /// <summary>
    /// 归档内容的期望 SHA256（中心 archive_item.sha256 下发）。
    /// 用途：Manifest 缺失时（历史/部分归档、只写了 blob 的场景）仍能做完整性校验并还原——
    /// 现场实测（2026-09-19）：blob 在、manifest 不在 → 还原直接报 FileNotFound，用户无法取回可读内容。
    /// </summary>
    public string? ExpectedSha256 { get; set; }

    /// <summary>占位快捷方式 URL，还原成功后删除（设计文档 29.10）。</summary>
    public string? ShortcutUrl { get; set; }
}

/// <summary>归档/还原执行结果。</summary>
public sealed class JobOutcome
{
    public bool Success { get; set; }
    public ArchiveResultCode Code { get; set; } = ArchiveResultCode.Unknown;
    public string? Message { get; set; }
    public string? Sha256 { get; set; }
    public string? StoragePath { get; set; }
    public string? ManifestPath { get; set; }
    public string? ShortcutUrl { get; set; }
    public string? RestoredServerRelativeUrl { get; set; }
    public ArchiveItemStatus NewStatus { get; set; }

    public static JobOutcome Ok(ArchiveItemStatus status) => new() { Success = true, Code = ArchiveResultCode.Ok, NewStatus = status };
    public static JobOutcome Fail(ArchiveResultCode code, string message, ArchiveItemStatus status) =>
        new() { Success = false, Code = code, Message = message, NewStatus = status };
}

/// <summary>归档/还原执行参数（流式、限速、缓冲）。对应设计文档 29.16.2。</summary>
public sealed class ArchiveRunnerOptions
{
    /// <summary>流式缓冲区大小，默认 1MB。内存不随文件大小线性增长。</summary>
    public int BufferSize { get; set; } = 1024 * 1024;

    /// <summary>限速：每秒最大字节数，0 表示不限速。</summary>
    public long MaxBytesPerSecond { get; set; } = 0;

    /// <summary>提交归档文件后是否重新读取归档文件并校验 SHA256；默认开启，超大批量归档可关闭以减少一遍存储读 I/O。</summary>
    public bool VerifyAfterCommit { get; set; } = true;

    /// <summary>复制过程中每处理多少字节上报一次进度。0 表示不上报中间进度。</summary>
    public long ProgressIntervalBytes { get; set; } = 32L * 1024 * 1024;

    /// <summary>复制过程进度回调，用于 Agent 续租。</summary>
    public Func<long, CancellationToken, Task>? ProgressReporter { get; set; }

    public static readonly ArchiveRunnerOptions Default = new();
}
