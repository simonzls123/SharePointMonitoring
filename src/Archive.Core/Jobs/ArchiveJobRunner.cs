using Archive.Core.Abstractions;
using Archive.Core.Models;
using Archive.Core.Open;
using Archive.Core.Storage;

namespace Archive.Core.Jobs;

/// <summary>
/// 归档执行器。对应设计文档 29.8 归档流程与「关键保护」。
/// 关键保护：未完成校验前不删源；未成功创建占位快捷方式前不删源；
/// 幂等（重复 archiveId 不产生多副本）；任一步失败进入失败状态，不静默跳过。
/// </summary>
public sealed class ArchiveJobRunner
{
    private readonly ISharePointGateway _sp;
    private readonly IArchiveStorage _storage;
    private readonly IClock _clock;
    private readonly ArchiveRunnerOptions _options;

    public ArchiveJobRunner(ISharePointGateway sp, IArchiveStorage storage, IClock? clock = null, ArchiveRunnerOptions? options = null)
    {
        _sp = sp ?? throw new ArgumentNullException(nameof(sp));
        _storage = storage ?? throw new ArgumentNullException(nameof(storage));
        _clock = clock ?? new SystemClock();
        _options = options ?? ArchiveRunnerOptions.Default;
    }

    public async Task<JobOutcome> RunArchiveAsync(ArchiveWorkItem item, CancellationToken ct = default)
    {
        if (item is null) throw new ArgumentNullException(nameof(item));

        // 1. 幂等：已归档则直接返回
        var existing = await _storage.ReadManifestAsync(item.ArchiveId, ct).ConfigureAwait(false);
        if (existing != null && await _storage.ExistsAsync(item.ArchiveId, ct).ConfigureAwait(false))
        {
            if (string.Equals(existing.Status, "Archived", StringComparison.OrdinalIgnoreCase)
                && !await _sp.ExistsAsync(item.SiteUrl, item.ServerRelativeUrl, ct).ConfigureAwait(false))
            {
                var dup = JobOutcome.Ok(ArchiveItemStatus.Archived);
                dup.Code = ArchiveResultCode.AlreadyProcessed;
                dup.Sha256 = existing.Sha256;
                dup.StoragePath = _storage.GetStoragePath(item.ArchiveId);
                dup.ManifestPath = _storage.GetManifestPath(item.ArchiveId);
                dup.ShortcutUrl = existing.ShortcutUrl;
                return dup;
            }

            if (!string.IsNullOrWhiteSpace(existing.Sha256))
            {
                var resumed = await CompleteArchiveSideEffectsAsync(item, existing, existing.Sha256!, ct).ConfigureAwait(false);
                if (resumed.Success) resumed.Code = ArchiveResultCode.AlreadyProcessed;
                return resumed;
            }
        }

        // 2. 存储可用性
        if (!await _storage.IsAvailableAsync(ct).ConfigureAwait(false))
            return JobOutcome.Fail(ArchiveResultCode.StorageUnavailable, "归档存储不可用", ArchiveItemStatus.ArchiveFailed);

        // 3. 再次读取 SharePoint 当前状态
        var file = await _sp.GetFileInfoAsync(item.SiteUrl, item.ServerRelativeUrl, ct).ConfigureAwait(false);
        if (file == null)
            return JobOutcome.Fail(ArchiveResultCode.FileNotFound, "源文件不存在", ArchiveItemStatus.ArchiveFailed);

        // 4. 确认文件未变化
        if (item.ExpectedLength > 0 && file.Length != item.ExpectedLength)
            return JobOutcome.Fail(ArchiveResultCode.FileChanged, "文件大小已变化", ArchiveItemStatus.ArchiveFailed);
        if (item.ExpectedModifiedUtc != default && Math.Abs((file.ModifiedUtc - item.ExpectedModifiedUtc).TotalSeconds) > 1)
            return JobOutcome.Fail(ArchiveResultCode.FileChanged, "文件已被修改", ArchiveItemStatus.ArchiveFailed);

        // 5. 排除签出/锁定/受保护
        if (file.IsExcludable)
            return JobOutcome.Fail(ArchiveResultCode.FileLockedOrCheckedOut, "文件签出/锁定/受保护，跳过归档", ArchiveItemStatus.ArchiveFailed);

        // 5.5 兜底：源文件已经是"归档占位"就绝不归档（扫描侧已做占位识别，这里是第二道闸门，
        //     防止"扫描→归档"窗口期内文件被换回占位时，把 500 字节空壳写进归档库）。
        if (file.Length <= PlaceholderMaxBytes && await IsAnyPlaceholderAsync(item, ct).ConfigureAwait(false))
            return JobOutcome.Fail(ArchiveResultCode.PlaceholderSource, "源文件是归档占位，已跳过归档", ArchiveItemStatus.ArchiveFailed);

        // 6. 流式读取 -> staging 写入并计算 SHA256
        string sha;
        using (var src = await _sp.OpenReadAsync(item.SiteUrl, item.ServerRelativeUrl, ct).ConfigureAwait(false))
        using (var staging = await _storage.OpenStagingWriteAsync(item.ArchiveId, ct).ConfigureAwait(false))
        {
            sha = await StreamCopier.CopyAndHashAsync(src, staging, _options, ct).ConfigureAwait(false);
        }

        // 7. 提交 staging -> 正式文件
        if (!await _storage.CommitAsync(item.ArchiveId, ct).ConfigureAwait(false))
            return JobOutcome.Fail(ArchiveResultCode.StorageUnavailable, "暂存文件提交失败", ArchiveItemStatus.ArchiveFailed);

        // 8. 校验：默认重读已提交文件计算 SHA256 比对（捕获存储损坏）。超大批量归档可配置关闭，减少一遍存储读 I/O。
        if (_options.VerifyAfterCommit && !await VerifyCommittedHashAsync(item.ArchiveId, sha, ct).ConfigureAwait(false))
        {
            await _storage.DeleteAsync(item.ArchiveId, ct).ConfigureAwait(false);
            return JobOutcome.Fail(ArchiveResultCode.HashMismatch, "归档文件 SHA256 校验失败", ArchiveItemStatus.ArchiveFailed);
        }

        // 9. 写 Manifest（含 SHA256）
        var manifest = Manifest.FromFileInfo(item.ArchiveId, item.FarmId, file);
        manifest.Sha256 = sha;
        manifest.Status = "Stored";
        await _storage.WriteManifestAsync(manifest, ct).ConfigureAwait(false);

        return await CompleteArchiveSideEffectsAsync(item, manifest, sha, ct).ConfigureAwait(false);

    }

    private async Task<JobOutcome> CompleteArchiveSideEffectsAsync(ArchiveWorkItem item, Manifest manifest, string sha, CancellationToken ct)
    {
        var current = await _sp.GetFileInfoAsync(item.SiteUrl, item.ServerRelativeUrl, ct).ConfigureAwait(false);
        // PRD v3 R8：保原名占位与源文件同路径——重跑时必须认出"这已经是本归档的占位"，
        // 否则会把占位当成"被修改过的源文件"而判定 FileChanged（由端到端重跑测试抓出）。
        if (current != null && current.Length <= PlaceholderMaxBytes && await IsOwnPlaceholderAsync(item, ct).ConfigureAwait(false))
            current = null;
        if (current != null)
        {
            if (item.ExpectedLength > 0 && current.Length != item.ExpectedLength)
                return JobOutcome.Fail(ArchiveResultCode.FileChanged, "文件大小已变化，不能完成归档删源", ArchiveItemStatus.ArchiveFailed);
            if (item.ExpectedModifiedUtc != default && Math.Abs((current.ModifiedUtc - item.ExpectedModifiedUtc).TotalSeconds) > 1)
                return JobOutcome.Fail(ArchiveResultCode.FileChanged, "文件已被修改，不能完成归档删源", ArchiveItemStatus.ArchiveFailed);
            if (current.IsExcludable)
                return JobOutcome.Fail(ArchiveResultCode.FileLockedOrCheckedOut, "文件签出/锁定/受保护，不能完成归档删源", ArchiveItemStatus.ArchiveFailed);
        }

        var mode = string.IsNullOrWhiteSpace(item.PlaceholderMode) ? "ReadOnlyProxy" : item.PlaceholderMode!;
        var shortcut = new ShortcutInfo
        {
            SiteUrl = item.SiteUrl,
            ListServerRelativeUrl = item.ListServerRelativeUrl,
            Title = item.FileName,
            RestoreUrl = BuildShortcutTargetUrl(item),
            OriginalSize = manifest.Length,
            ArchivedAtUtc = _clock.UtcNow,
            ArchiveId = item.ArchiveId,
            Mode = mode,                       // PRD v3 R8：默认保原名占位
            FileName = item.FileName,
            Sha256 = sha,
            OpenUrl = BuildOpenUrl(item)
        };

        // PRD v3 R8：保原名占位的路径与源文件**同名**——此时必须先删源再写占位，
        // 否则"先建占位、后删源"会把刚写好的占位一起删掉（实测由端到端测试抓出）。
        // 若"先删源再写占位"中途失败：归档内容与 Manifest 已落库校验，任务按失败处理，
        // 重试会走 RunArchiveAsync 的 resume 分支重新补齐占位（幂等），不会丢内容。
        var placeholderUrl = ArchivePlaceholderPlan.BuildPlaceholderUrl(item.ListServerRelativeUrl, item.FileName, mode);
        var samePath = string.Equals(NormalizeUrl(placeholderUrl), NormalizeUrl(item.ServerRelativeUrl), StringComparison.OrdinalIgnoreCase);
        var hadSource = current != null;   // 真正还有源文件要删（false = 已经是本归档的占位，重跑场景）

        if (samePath && hadSource)
        {
            try
            {
                await _sp.DeleteFileAsync(item.SiteUrl, item.ServerRelativeUrl, ct).ConfigureAwait(false);
                if (await _sp.ExistsAsync(item.SiteUrl, item.ServerRelativeUrl, ct).ConfigureAwait(false))
                    return JobOutcome.Fail(ArchiveResultCode.SourceDeleteFailed, "源文件删除后仍然存在，归档未完成", ArchiveItemStatus.ArchiveFailed);
            }
            catch (Exception ex)
            {
                return JobOutcome.Fail(ArchiveResultCode.SourceDeleteFailed, "源文件删除失败：" + ex.Message, ArchiveItemStatus.ArchiveFailed);
            }
        }

        string shortcutUrl;
        try
        {
            shortcutUrl = await _sp.CreateShortcutAsync(shortcut, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return JobOutcome.Fail(ArchiveResultCode.ShortcutFailed, "占位创建失败：" + ex.Message, ArchiveItemStatus.ArchiveFailed);
        }

        if (!samePath && hadSource)
        {
            try
            {
                await _sp.DeleteFileAsync(item.SiteUrl, item.ServerRelativeUrl, ct).ConfigureAwait(false);
                if (await _sp.ExistsAsync(item.SiteUrl, item.ServerRelativeUrl, ct).ConfigureAwait(false))
                    return JobOutcome.Fail(ArchiveResultCode.SourceDeleteFailed, "源文件删除后仍然存在，归档未完成", ArchiveItemStatus.ArchiveFailed);
            }
            catch (Exception ex)
            {
                return JobOutcome.Fail(ArchiveResultCode.SourceDeleteFailed, "源文件删除失败：" + ex.Message, ArchiveItemStatus.ArchiveFailed);
            }
        }

        manifest.Status = "Archived";
        manifest.Sha256 = sha;
        manifest.ShortcutUrl = shortcutUrl;
        manifest.SourceDeletedAt = _clock.UtcNow;
        await _storage.WriteManifestAsync(manifest, ct).ConfigureAwait(false);

        var ok = JobOutcome.Ok(ArchiveItemStatus.Archived);
        ok.Sha256 = sha;
        ok.StoragePath = _storage.GetStoragePath(item.ArchiveId);
        ok.ManifestPath = _storage.GetManifestPath(item.ArchiveId);
        ok.ShortcutUrl = shortcutUrl;
        return ok;
    }

    private async Task<bool> VerifyCommittedHashAsync(string archiveId, string expectedSha, CancellationToken ct)
    {
        using var stored = await _storage.OpenReadAsync(archiveId, ct).ConfigureAwait(false);
        var verifyHash = await StreamCopier.ComputeHashAsync(stored, _options.BufferSize, ct).ConfigureAwait(false);
        return string.Equals(verifyHash, expectedSha, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>只读打开入口（PRD v3 R8）：/open/{archiveId}/{fileName}，供占位与降级链引用。</summary>
    private static string? BuildOpenUrl(ArchiveWorkItem item)
    {
        if (string.IsNullOrWhiteSpace(item.OpenUrlBase)) return null;
        var name = string.IsNullOrWhiteSpace(item.FileName) ? item.ArchiveId : item.FileName;
        return item.OpenUrlBase!.TrimEnd('/') + "/" + Uri.EscapeDataString(item.ArchiveId) + "/" + Uri.EscapeDataString(name);
    }

    private static string NormalizeUrl(string? url)
        => (url ?? string.Empty).Replace('\\', '/').TrimEnd('/');

    /// <summary>占位文件体积上限（超过就不可能是占位，避免读取大文件）。</summary>
    private const long PlaceholderMaxBytes = 64 * 1024;

    /// <summary>该路径上的文件是否就是"本归档自己的占位"。</summary>
    private async Task<bool> IsOwnPlaceholderAsync(ArchiveWorkItem item, CancellationToken ct)
    {
        try
        {
            using var stream = await _sp.OpenReadAsync(item.SiteUrl, item.ServerRelativeUrl, ct).ConfigureAwait(false);
            using var reader = new System.IO.StreamReader(stream, System.Text.Encoding.UTF8, false, 4096, leaveOpen: true);
            var text = await reader.ReadToEndAsync().ConfigureAwait(false);
            return ArchivePlaceholderPlan.TryParse(text, out var info)
                   && string.Equals(info!.ArchiveId, item.ArchiveId, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    /// <summary>该路径上的文件是否是**任意**归档占位（不关心是哪个 archiveId）。</summary>
    private async Task<bool> IsAnyPlaceholderAsync(ArchiveWorkItem item, CancellationToken ct)
    {
        try
        {
            using var stream = await _sp.OpenReadAsync(item.SiteUrl, item.ServerRelativeUrl, ct).ConfigureAwait(false);
            var buffer = new byte[64];
            var read = 0;
            while (read < buffer.Length)
            {
                var n = await stream.ReadAsync(buffer, read, buffer.Length - read, ct).ConfigureAwait(false);
                if (n <= 0) break;
                read += n;
            }
            if (read <= 0) return false;
            return ArchivePlaceholderPlan.LooksLikePlaceholder(System.Text.Encoding.UTF8.GetString(buffer, 0, read));
        }
        catch { return false; }
    }

    private static string BuildShortcutTargetUrl(ArchiveWorkItem item)
    {
        if (string.Equals(item.ShortcutMode, "OfficeOpen", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(item.OpenUrlBase))
        {
            var openUrl = item.OpenUrlBase!.TrimEnd('/') + "/"
                + Uri.EscapeDataString(item.ArchiveId) + "/"
                + Uri.EscapeDataString(string.IsNullOrWhiteSpace(item.FileName) ? item.ArchiveId : item.FileName);
            return WrapOfficeProtocol(openUrl, item.FileName);
        }

        return item.RestoreUrlBase.TrimEnd('?') + "?archiveId=" + Uri.EscapeDataString(item.ArchiveId);
    }

    private static string WrapOfficeProtocol(string url, string fileName)
    {
        var ext = Path.GetExtension(fileName ?? string.Empty).ToLowerInvariant();
        var scheme = ext switch
        {
            ".doc" or ".docx" or ".docm" or ".dot" or ".dotx" or ".dotm" => "ms-word:ofv%7Cu%7C",
            ".xls" or ".xlsx" or ".xlsm" or ".xlsb" or ".xlt" or ".xltx" or ".xltm" => "ms-excel:ofv%7Cu%7C",
            ".ppt" or ".pptx" or ".pptm" or ".pot" or ".potx" or ".potm" => "ms-powerpoint:ofv%7Cu%7C",
            _ => string.Empty
        };
        return scheme + url;
    }
}
