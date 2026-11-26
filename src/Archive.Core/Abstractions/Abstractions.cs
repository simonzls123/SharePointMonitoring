using Archive.Core.Models;

namespace Archive.Core.Abstractions;

/// <summary>可注入时钟，便于测试。</summary>
public interface IClock
{
    DateTime UtcNow { get; }
}

public sealed class SystemClock : IClock
{
    public DateTime UtcNow => DateTime.UtcNow;
}

/// <summary>
/// SharePoint 文档库网关。隔离 SharePoint Server Object Model，
/// 使归档/还原核心逻辑可在无 SharePoint 环境下测试（用本地文件模拟实现）。
/// 真实实现由 Archive.Agent 在 SharePoint Farm 服务器上提供（设计文档 29.2）。
/// </summary>
public interface ISharePointGateway
{
    Task<SharePointFileInfo?> GetFileInfoAsync(string siteUrl, string serverRelativeUrl, CancellationToken ct = default);
    Task<Stream> OpenReadAsync(string siteUrl, string serverRelativeUrl, CancellationToken ct = default);
    Task WriteFileAsync(string siteUrl, string serverRelativeUrl, Stream content, bool overwrite, CancellationToken ct = default);
    Task DeleteFileAsync(string siteUrl, string serverRelativeUrl, CancellationToken ct = default);
    Task<bool> ExistsAsync(string siteUrl, string serverRelativeUrl, CancellationToken ct = default);

    /// <summary>创建占位快捷方式，返回占位项 URL。</summary>
    Task<string> CreateShortcutAsync(ShortcutInfo info, CancellationToken ct = default);
    Task RemoveShortcutAsync(string siteUrl, string shortcutUrl, CancellationToken ct = default);

    /// <summary>还原前校验用户当前对目标库的访问权限（设计文档 29.11）。</summary>
    Task<bool> UserHasAccessAsync(string siteUrl, string serverRelativeUrl, string userLogin, CancellationToken ct = default);

    /// <summary>列举指定文件夹下的文件，用于候选扫描。</summary>
    Task<IReadOnlyList<SharePointFileInfo>> ListFilesAsync(string siteUrl, string folderServerRelativeUrl, CancellationToken ct = default);

    /// <summary>
    /// 读取一个 Site Collection 在 [sinceUtc, untilUtc) 区间的审计条目（设计文档审计采集）。
    /// 权威的"谁对哪个对象做了什么动作"来源。真实实现走 SPAuditQuery（Server Object Model）。
    /// 需该站点集已开启审计并勾选相应事件，否则返回空。
    /// </summary>
    Task<IReadOnlyList<SharePointAuditEntry>> QueryAuditEntriesAsync(
        string siteUrl, DateTime sinceUtc, DateTime untilUtc, int maxRows, CancellationToken ct = default);
}

/// <summary>
/// Optional streaming file enumeration for large libraries. Gateways that implement this avoid building
/// a complete file list before candidate policy evaluation starts.
/// </summary>
public interface ISharePointFileEnumerator
{
    Task EnumerateFilesAsync(
        string siteUrl,
        string folderServerRelativeUrl,
        Func<SharePointFileInfo, CancellationToken, Task> onFile,
        CancellationToken ct = default);
}

/// <summary>
/// 归档存储（廉价磁盘 / SMB / NAS）。先写 staging，校验通过后 commit 为正式文件。
/// </summary>
public interface IArchiveStorage
{
    Task<Stream> OpenStagingWriteAsync(string archiveId, CancellationToken ct = default);

    /// <summary>将 staging 文件提交为正式 .bin 文件。</summary>
    Task<bool> CommitAsync(string archiveId, CancellationToken ct = default);

    Task<Stream> OpenReadAsync(string archiveId, CancellationToken ct = default);
    Task WriteManifestAsync(Manifest manifest, CancellationToken ct = default);
    Task<Manifest?> ReadManifestAsync(string archiveId, CancellationToken ct = default);
    Task<bool> ExistsAsync(string archiveId, CancellationToken ct = default);
    Task DeleteAsync(string archiveId, CancellationToken ct = default);

    /// <summary>
    /// Replace this archive's physical content with a reference to a canonical archive. The manifest remains
    /// per-archive, while OpenReadAsync must transparently read the canonical content.
    /// </summary>
    Task<bool> ReferenceContentAsync(string archiveId, string canonicalArchiveId, CancellationToken ct = default);

    string GetStoragePath(string archiveId);
    string GetManifestPath(string archiveId);

    /// <summary>存储可用性检查（设计文档 24 风险控制）。</summary>
    Task<bool> IsAvailableAsync(CancellationToken ct = default);
}
