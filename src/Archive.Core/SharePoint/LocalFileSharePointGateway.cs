using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Archive.Core.Open;
using Archive.Core.Abstractions;
using Archive.Core.Models;

namespace Archive.Core.SharePoint;

/// <summary>
/// 用本地文件系统模拟 SharePoint 文档库的网关实现。
/// 用于开发、CI 与无 SharePoint 环境下测试归档/还原核心逻辑；
/// 生产环境由 Archive.Agent 提供基于 SharePoint Server Object Model 的真实实现。
/// </summary>
public sealed class LocalFileSharePointGateway : ISharePointGateway, ISharePointFileEnumerator
{
    private readonly string _root;
    private readonly ConcurrentDictionary<string, FileOverride> _overrides = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _deniedUsers = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 构造时尝试创建根目录，但**不因失败而抛异常**：现场实测（2026-09-19，中心服务以 LocalSystem 运行、
    /// `Archive:SharePointRoot` 指向不可写路径 `D:\SharePointData`），构造函数抛
    /// UnauthorizedAccessException 会让所有依赖本网关的接口（连只读的 `/api/archive/policies`）全部 500。
    /// 目录改为"按需创建"，具体文件操作再暴露真实错误，由失败方自己报错。
    /// </summary>
    public LocalFileSharePointGateway(string rootPath)
    {
        _root = rootPath ?? throw new ArgumentNullException(nameof(rootPath));
        try { Directory.CreateDirectory(_root); }
        catch (Exception ex) { InitError = ex; }
    }

    /// <summary>根目录初始化失败的异常（null = 成功）。部署自检可据此提示"SharePointRoot 不可写"。</summary>
    public Exception? InitError { get; }

    /// <summary>测试辅助：写入一个模拟文件。</summary>
    public void PutFile(string serverRelativeUrl, byte[] content, DateTime? modifiedUtc = null)
    {
        var path = ToLocalPath(serverRelativeUrl);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, content);
        if (modifiedUtc.HasValue) File.SetLastWriteTimeUtc(path, modifiedUtc.Value);
    }

    /// <summary>测试辅助：覆盖文件元数据/状态标志。</summary>
    public void Configure(string serverRelativeUrl, Action<FileOverride> configure)
        => configure(_overrides.GetOrAdd(Normalize(serverRelativeUrl), _ => new FileOverride()));

    public void DenyUser(string userLogin) => _deniedUsers.Add(userLogin);

    public Task<SharePointFileInfo?> GetFileInfoAsync(string siteUrl, string serverRelativeUrl, CancellationToken ct = default)
    {
        var path = ToLocalPath(serverRelativeUrl);
        if (!File.Exists(path)) return Task.FromResult<SharePointFileInfo?>(null);

        var fi = new FileInfo(path);
        var ov = _overrides.TryGetValue(Normalize(serverRelativeUrl), out var o) ? o : new FileOverride();
        var info = new SharePointFileInfo
        {
            SiteUrl = siteUrl,
            ServerRelativeUrl = serverRelativeUrl,
            FileName = fi.Name,
            Length = ov.Length ?? fi.Length,
            ContentType = "Document",
            Author = ov.Author ?? "domain\\seed",
            Editor = ov.Editor ?? "domain\\seed",
            CreatedUtc = ov.CreatedUtc ?? fi.CreationTimeUtc,
            ModifiedUtc = ov.ModifiedUtc ?? fi.LastWriteTimeUtc,
            WebId = DeterministicGuid(siteUrl + "|web"),
            ListId = DeterministicGuid(ListFolderOf(serverRelativeUrl)),
            ItemId = ov.ItemId ?? Math.Abs(Normalize(serverRelativeUrl).GetHashCode()) % 100000,
            FileUniqueId = DeterministicGuid(serverRelativeUrl),
            IsCheckedOut = ov.IsCheckedOut,
            IsLocked = ov.IsLocked,
            IsRecord = ov.IsRecord,
            HasLegalHold = ov.HasLegalHold,
            IsIrmProtected = ov.IsIrmProtected,
            HasPendingWorkflow = ov.HasPendingWorkflow
        };
        return Task.FromResult<SharePointFileInfo?>(info);
    }

    public Task<Stream> OpenReadAsync(string siteUrl, string serverRelativeUrl, CancellationToken ct = default)
    {
        Stream s = new FileStream(ToLocalPath(serverRelativeUrl), FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, useAsync: true);
        return Task.FromResult(s);
    }

    public async Task WriteFileAsync(string siteUrl, string serverRelativeUrl, Stream content, bool overwrite, CancellationToken ct = default)
    {
        var path = ToLocalPath(serverRelativeUrl);
        if (!overwrite && File.Exists(path))
            throw new IOException($"目标已存在: {serverRelativeUrl}");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var dest = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 1024, useAsync: true);
        await content.CopyToAsync(dest, 1024 * 1024, ct).ConfigureAwait(false);
    }

    public Task DeleteFileAsync(string siteUrl, string serverRelativeUrl, CancellationToken ct = default)
    {
        var path = ToLocalPath(serverRelativeUrl);
        if (File.Exists(path)) File.Delete(path);
        return Task.CompletedTask;
    }

    public Task<bool> ExistsAsync(string siteUrl, string serverRelativeUrl, CancellationToken ct = default)
        => Task.FromResult(File.Exists(ToLocalPath(serverRelativeUrl)));

    public Task<string> CreateShortcutAsync(ShortcutInfo info, CancellationToken ct = default)
    {
        // PRD v3 R8：默认"保原名占位"（ReadOnlyProxy/RecallOnly）；旧版 .url 仅在显式模式下列用
        var proxyMode = string.Equals(info.Mode, PlaceholderModes.ReadOnlyProxy, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(info.Mode, PlaceholderModes.RecallOnly, StringComparison.OrdinalIgnoreCase);
        var leaf = ArchivePlaceholderPlan.BuildFileName(
            string.IsNullOrWhiteSpace(info.FileName) ? info.Title : info.FileName) + (proxyMode ? string.Empty : ".url");
        var shortcutUrl = ArchivePlaceholderPlan.BuildPlaceholderUrl(info.ListServerRelativeUrl,
            string.IsNullOrWhiteSpace(info.FileName) ? info.Title : info.FileName, info.Mode);
        var path = ToLocalPath(shortcutUrl);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var content = proxyMode
            ? ArchivePlaceholderPlan.BuildContent(new PlaceholderInfo
            {
                ArchiveId = info.ArchiveId, FileName = leaf, OriginalSize = info.OriginalSize,
                Sha256 = info.Sha256, ArchivedAtUtc = info.ArchivedAtUtc, Mode = info.Mode,
                OpenUrl = info.OpenUrl, RestoreUrl = info.RestoreUrl
            })
            : $"[InternetShortcut]\r\nURL={info.RestoreUrl}\r\n; Archived={info.ArchivedAtUtc:o}\r\n; ArchiveId={info.ArchiveId}\r\n; OriginalSize={info.OriginalSize}\r\n";
        File.WriteAllText(path, content);
        info.CreatedShortcutUrl = shortcutUrl;
        return Task.FromResult(shortcutUrl);
    }

    public Task RemoveShortcutAsync(string siteUrl, string shortcutUrl, CancellationToken ct = default)
    {
        var path = ToLocalPath(shortcutUrl);
        if (File.Exists(path)) File.Delete(path);
        return Task.CompletedTask;
    }

    public Task<bool> UserHasAccessAsync(string siteUrl, string serverRelativeUrl, string userLogin, CancellationToken ct = default)
        => Task.FromResult(!_deniedUsers.Contains(userLogin));

    private readonly List<SharePointAuditEntry> _auditEntries = new();

    /// <summary>测试辅助：注入模拟审计条目。</summary>
    public void AddAuditEntry(SharePointAuditEntry entry) => _auditEntries.Add(entry);

    public Task<IReadOnlyList<SharePointAuditEntry>> QueryAuditEntriesAsync(
        string siteUrl, DateTime sinceUtc, DateTime untilUtc, int maxRows, CancellationToken ct = default)
    {
        var hits = _auditEntries
            .Where(e => e.OccurredUtc >= sinceUtc && e.OccurredUtc < untilUtc)
            .OrderBy(e => e.OccurredUtc)
            .Take(maxRows)
            .ToList();
        return Task.FromResult<IReadOnlyList<SharePointAuditEntry>>(hits);
    }

    public async Task<IReadOnlyList<SharePointFileInfo>> ListFilesAsync(string siteUrl, string folderServerRelativeUrl, CancellationToken ct = default)
    {
        var result = new List<SharePointFileInfo>();
        await EnumerateFilesAsync(siteUrl, folderServerRelativeUrl, (file, _) =>
        {
            result.Add(file);
            return Task.CompletedTask;
        }, ct).ConfigureAwait(false);
        return result;
    }

    public async Task EnumerateFilesAsync(
        string siteUrl,
        string folderServerRelativeUrl,
        Func<SharePointFileInfo, CancellationToken, Task> onFile,
        CancellationToken ct = default)
    {
        if (onFile is null) throw new ArgumentNullException(nameof(onFile));

        var folder = ToLocalPath(folderServerRelativeUrl);
        if (Directory.Exists(folder))
        {
            foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
            {
                ct.ThrowIfCancellationRequested();
                if (file.EndsWith(".url", StringComparison.OrdinalIgnoreCase)) continue; // 跳过占位
                var sru = ToServerRelativeUrl(file);
                var info = await GetFileInfoAsync(siteUrl, sru, ct).ConfigureAwait(false);
                if (info != null)
                    await onFile(info, ct).ConfigureAwait(false);
            }
        }
    }

    // —— 路径映射 ——
    private string ToLocalPath(string serverRelativeUrl)
    {
        var rel = Normalize(serverRelativeUrl).TrimStart('/').Replace('/', Path.DirectorySeparatorChar);
        var full = Path.GetFullPath(Path.Combine(_root, rel));
        if (!full.StartsWith(Path.GetFullPath(_root), StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("路径越界");
        return full;
    }

    private string ToServerRelativeUrl(string localPath)
    {
        var rel = Path.GetFullPath(localPath).Substring(Path.GetFullPath(_root).Length).Replace(Path.DirectorySeparatorChar, '/');
        return "/" + rel.TrimStart('/');
    }

    private static string Normalize(string url) => "/" + (url ?? string.Empty).Trim().TrimStart('/');
    private static string ListFolderOf(string serverRelativeUrl)
    {
        var n = Normalize(serverRelativeUrl);
        var idx = n.LastIndexOf('/');
        return idx > 0 ? n.Substring(0, idx) : n;
    }

    private static string SafeName(string title)
    {
        foreach (var c in Path.GetInvalidFileNameChars()) title = title.Replace(c, '_');
        return title;
    }

    private static Guid DeterministicGuid(string input)
    {
        using var md5 = MD5.Create();
        return new Guid(md5.ComputeHash(Encoding.UTF8.GetBytes(input)));
    }

    /// <summary>文件元数据/状态覆盖项（测试用）。</summary>
    public sealed class FileOverride
    {
        public DateTime? ModifiedUtc { get; set; }
        public DateTime? CreatedUtc { get; set; }
        public long? Length { get; set; }
        public string? Author { get; set; }
        public string? Editor { get; set; }
        public int? ItemId { get; set; }
        public bool IsCheckedOut { get; set; }
        public bool IsLocked { get; set; }
        public bool IsRecord { get; set; }
        public bool HasLegalHold { get; set; }
        public bool IsIrmProtected { get; set; }
        public bool HasPendingWorkflow { get; set; }
    }
}
