using Archive.Core.Abstractions;
using Archive.Core.Models;
using Archive.Core.Open;
using Archive.Core.Storage;

namespace Archive.Core.Jobs;

/// <summary>
/// 还原执行器。对应设计文档 29.10 还原流程与还原规则。
/// 还原前校验权限与归档文件完整性；原路径冲突按 Rename/Overwrite/Fail 处理；
/// 校验失败阻止还原并标记 RestoreFailed。
/// </summary>
public sealed class RestoreJobRunner
{
    private readonly ISharePointGateway _sp;
    private readonly IArchiveStorage _storage;
    private readonly IClock _clock;
    private readonly ArchiveRunnerOptions _options;

    public RestoreJobRunner(ISharePointGateway sp, IArchiveStorage storage, IClock? clock = null, ArchiveRunnerOptions? options = null)
    {
        _sp = sp ?? throw new ArgumentNullException(nameof(sp));
        _storage = storage ?? throw new ArgumentNullException(nameof(storage));
        _clock = clock ?? new SystemClock();
        _options = options ?? ArchiveRunnerOptions.Default;
    }

    public async Task<JobOutcome> RunRestoreAsync(RestoreWorkItem item, CancellationToken ct = default)
    {
        if (item is null) throw new ArgumentNullException(nameof(item));

        // 1. 权限校验（不允许仅凭 archiveId 还原）
        if (!await _sp.UserHasAccessAsync(item.TargetSiteUrl, item.TargetServerRelativeUrl, item.RequestedByLogin, ct).ConfigureAwait(false))
            return JobOutcome.Fail(ArchiveResultCode.PermissionDenied, "用户无目标库访问权限", ArchiveItemStatus.RestoreFailed);

        // 2. 读取归档文件与 Manifest（Manifest 缺失时用中心下发的 SHA256 兜底校验，见 RestoreWorkItem.ExpectedSha256）
        var manifest = await _storage.ReadManifestAsync(item.ArchiveId, ct).ConfigureAwait(false);
        if (!await _storage.ExistsAsync(item.ArchiveId, ct).ConfigureAwait(false))
            return JobOutcome.Fail(ArchiveResultCode.FileNotFound, "归档文件或清单不存在", ArchiveItemStatus.RestoreFailed);
        // 期望哈希有**两个来源**：归档清单（.json）与中心下发的 archive_item.sha256。
        // 现场缺陷（2026-09-23 真机复现）：编辑写回更新了内容与中心记录，但**没刷新清单**，
        // 于是"编辑过的归档文件"还原时按清单里的旧哈希校验 → 稳定报 HashMismatch（用户改了却还原不回来）。
        // 现在：两个哈希任一与内容一致即通过；两个都没有才判"无可用校验哈希"。
        var expectedHashes = new List<string>();
        if (!string.IsNullOrWhiteSpace(manifest?.Sha256)) expectedHashes.Add(manifest!.Sha256!);
        if (!string.IsNullOrWhiteSpace(item.ExpectedSha256)) expectedHashes.Add(item.ExpectedSha256!);
        if (expectedHashes.Count == 0)
            return JobOutcome.Fail(ArchiveResultCode.FileNotFound, "归档文件或清单不存在（无可用校验哈希）", ArchiveItemStatus.RestoreFailed);

        // 3. 完整性校验
        string verifyHash;
        using (var stored = await _storage.OpenReadAsync(item.ArchiveId, ct).ConfigureAwait(false))
            verifyHash = await StreamCopier.ComputeHashAsync(stored, _options.BufferSize, ct).ConfigureAwait(false);

        if (!expectedHashes.Any(h => string.Equals(h, verifyHash, StringComparison.OrdinalIgnoreCase)))
            return JobOutcome.Fail(ArchiveResultCode.HashMismatch, "归档文件校验失败，阻止还原", ArchiveItemStatus.RestoreFailed);

        // 4. 目标路径冲突处理
        var target = item.TargetServerRelativeUrl;
        var overwrite = false;
        if (await _sp.ExistsAsync(item.TargetSiteUrl, target, ct).ConfigureAwait(false))
        {
            // PRD v3 R8：保原名占位就在原路径上——它不是"别人的同名文件"，而是本归档的占位，
            // 必须直接覆盖还原，否则每次还原都会被误判为冲突并改名。
            //
            // 现场缺陷（2026-09-23，真机实测）：原来只按"ShortcutUrl == 目标路径"就认定是**自己的占位**，
            // 于是当有人在这个路径上**重新上传了同名新文件**（占位已被替换）时，还原会把用户的新文件**静默覆盖**——
            // 实测：往已归档项的原路径上传 5MB/6.5MB 新文件后触发还原，两个文件都被 262KB 的归档内容盖掉，
            // 连 conflictMode=Fail 都不生效。正确判定必须**读文件头确认那确实是占位**（内容以 [SPS-ARCHIVED-V1] 开头
            // 且是本 archiveId 的占位）；不是占位就按冲突模式走（Fail/Rename/Overwrite）。
            var isOwnPlaceholder = false;
            if (!string.IsNullOrEmpty(item.ShortcutUrl)
                && string.Equals(NormalizePath(item.ShortcutUrl!), NormalizePath(target), StringComparison.OrdinalIgnoreCase))
            {
                isOwnPlaceholder = await IsOwnPlaceholderAtAsync(item.TargetSiteUrl, target, item.ArchiveId, ct).ConfigureAwait(false);
            }
            if (isOwnPlaceholder)
            {
                overwrite = true;
            }
            else switch (item.ConflictMode)
            {
                case ConflictMode.Fail:
                    return JobOutcome.Fail(ArchiveResultCode.TargetConflict, "原路径已存在同名文件", ArchiveItemStatus.RestoreFailed);
                case ConflictMode.Overwrite:
                    overwrite = true;
                    break;
                default: // Rename
                    target = MakeRestoredPath(target, _clock.UtcNow);
                    break;
            }
        }

        // 5. 流式写回原文档库
        using (var stored = await _storage.OpenReadAsync(item.ArchiveId, ct).ConfigureAwait(false))
            await _sp.WriteFileAsync(item.TargetSiteUrl, target, stored, overwrite, ct).ConfigureAwait(false);

        // 6. 删除占位（PRD v3 R8：保原名占位与源文件同路径——同路径时必须跳过删除，
        //    否则会把刚还原好的文件删掉；这是由端到端测试抓到的真实缺陷）
        //
        // 现场缺陷（2026-09-23，真机 + 单测双重复现）：这一步原来**只要 ShortcutUrl != 还原目标就删**，
        // 于是"目标被别人放了新文件 → 改名还原"时，会把这个**用户的新文件**当占位删掉
        // （单测：改名还原后原路径文件消失，FileNotFoundException）。正确语义是：
        // **只有确认 ShortcutUrl 上确实是"本归档自己的占位"才删**；不是占位就绝不动它。
        var samePath = !string.IsNullOrEmpty(item.ShortcutUrl)
            && string.Equals(NormalizePath(item.ShortcutUrl!), NormalizePath(target), StringComparison.OrdinalIgnoreCase);
        if (!string.IsNullOrEmpty(item.ShortcutUrl) && !samePath)
        {
            var shortcutIsOwnPlaceholder = await IsOwnPlaceholderAtAsync(item.TargetSiteUrl, item.ShortcutUrl!, item.ArchiveId, ct).ConfigureAwait(false);
            if (shortcutIsOwnPlaceholder)
                await _sp.RemoveShortcutAsync(item.TargetSiteUrl, item.ShortcutUrl!, ct).ConfigureAwait(false);
        }

        var ok = JobOutcome.Ok(ArchiveItemStatus.Restored);
        ok.RestoredServerRelativeUrl = target;
        return ok;
    }

    private static string NormalizePath(string? p) => (p ?? string.Empty).Replace('\\', '/').TrimEnd('/');

    /// <summary>占位文件体积上限（超过就不可能是占位，避免读取大文件）。</summary>
    private const long PlaceholderMaxBytes = 64 * 1024;

    /// <summary>
    /// 目标路径上的文件是否就是**本归档自己的占位**（内容以 [SPS-ARCHIVED-V1] 开头且 archiveId 对得上）。
    /// 只有确认为占位才允许"直接覆盖还原"；否则说明有人在该路径放了新文件，必须按冲突模式处理。
    /// </summary>
    private async Task<bool> IsOwnPlaceholderAtAsync(string siteUrl, string serverRelativeUrl, string archiveId, CancellationToken ct)
    {
        try
        {
            var info = await _sp.GetFileInfoAsync(siteUrl, serverRelativeUrl, ct).ConfigureAwait(false);
            if (info == null || info.Length <= 0 || info.Length > PlaceholderMaxBytes) return false;
            using var stream = await _sp.OpenReadAsync(siteUrl, serverRelativeUrl, ct).ConfigureAwait(false);
            var buffer = new byte[Math.Min(PlaceholderMaxBytes, info.Length)];
            var read = 0;
            while (read < buffer.Length)
            {
                var n = await stream.ReadAsync(buffer, read, buffer.Length - read, ct).ConfigureAwait(false);
                if (n <= 0) break;
                read += n;
            }
            if (read <= 0) return false;
            var text = System.Text.Encoding.UTF8.GetString(buffer, 0, read);
            return ArchivePlaceholderPlan.TryParse(text, out var info2)
                   && string.Equals(info2!.ArchiveId, archiveId, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    internal static string MakeRestoredPath(string serverRelativeUrl, DateTime nowUtc)
    {
        var slash = serverRelativeUrl.LastIndexOf('/');
        var dir = slash >= 0 ? serverRelativeUrl.Substring(0, slash) : string.Empty;
        var name = slash >= 0 ? serverRelativeUrl.Substring(slash + 1) : serverRelativeUrl;
        var dot = name.LastIndexOf('.');
        var stem = dot > 0 ? name.Substring(0, dot) : name;
        var ext = dot > 0 ? name.Substring(dot) : string.Empty;
        return $"{dir}/{stem}.restored-{nowUtc:yyyyMMddHHmm}{ext}";
    }
}
