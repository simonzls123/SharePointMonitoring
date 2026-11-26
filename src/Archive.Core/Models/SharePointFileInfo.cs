namespace Archive.Core.Models;

/// <summary>
/// SharePoint 文档库中一个文件的元数据。由 ISharePointGateway 提供。
/// 用于归档读取、候选判定与还原写回，不包含文件正文（正文走流式读取）。
/// </summary>
public sealed class SharePointFileInfo
{
    public string SiteUrl { get; set; } = string.Empty;
    public Guid WebId { get; set; }
    public Guid ListId { get; set; }
    public int ItemId { get; set; }
    public Guid FileUniqueId { get; set; }

    /// <summary>Server Relative URL，例如 /sites/projectA/Shared Documents/a.zip。</summary>
    public string ServerRelativeUrl { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public long Length { get; set; }
    public string? ContentType { get; set; }
    public string? Author { get; set; }
    public string? Editor { get; set; }
    public DateTime CreatedUtc { get; set; }
    public DateTime ModifiedUtc { get; set; }

    // —— 必须排除的状态（设计文档 29.6）——
    public bool IsCheckedOut { get; set; }
    public bool IsLocked { get; set; }
    public bool IsRecord { get; set; }
    public bool HasLegalHold { get; set; }
    public bool IsIrmProtected { get; set; }
    public bool HasPendingWorkflow { get; set; }

    public bool IsExcludable => IsCheckedOut || IsLocked || IsRecord || HasLegalHold || IsIrmProtected || HasPendingWorkflow;
}

/// <summary>占位快捷方式信息（设计文档 29.9）。</summary>
public sealed class ShortcutInfo
{
    public string SiteUrl { get; set; } = string.Empty;
    public string ListServerRelativeUrl { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string RestoreUrl { get; set; } = string.Empty;
    public long OriginalSize { get; set; }
    public DateTime ArchivedAtUtc { get; set; }
    public string ArchiveId { get; set; } = string.Empty;

    /// <summary>
    /// 占位模式（PRD v3 R8）：
    ///   ReadOnlyProxy / RecallOnly → **保留原文件名与扩展名**，内容为归档标记（真实内容由只读代理提供）；
    ///   RestorePage / OfficeOpen → 旧版 .url 快捷方式（兼容既有归档，默认不再使用）。
    /// </summary>
    public string Mode { get; set; } = "ReadOnlyProxy";
    /// <summary>原文件名（含扩展名）——占位保原名用。</summary>
    public string? FileName { get; set; }
    /// <summary>归档内容 SHA256（写入占位便于校验与排障）。</summary>
    public string? Sha256 { get; set; }
    /// <summary>只读打开入口（中心 API，inline + Range）。</summary>
    public string? OpenUrl { get; set; }

    /// <summary>创建成功后返回的占位项 URL。</summary>
    public string? CreatedShortcutUrl { get; set; }
}
