using Archive.Core.Abstractions;
using Archive.Core.Models;

namespace Archive.Core.Scan;

/// <summary>
/// 归档候选扫描。对应设计文档 29.6「策略条件」与「必须排除」。
/// 所有已设置的积极条件按 AND 组合，且必须先通过排除规则（签出/锁定/Record/IRM/排除路径/最近修改保护）。
/// 一期仅在策略限定的 Site/文档库/文件夹范围扫描，不做全场无差别扫描。
/// </summary>
public sealed class ArchiveCandidateScanner
{
    private readonly ISharePointGateway _sp;

    public ArchiveCandidateScanner(ISharePointGateway sp) => _sp = sp ?? throw new ArgumentNullException(nameof(sp));

    public async Task<IReadOnlyList<ArchiveCandidate>> ScanAsync(ArchivePolicySpec policy, DateTime nowUtc, CancellationToken ct = default)
    {
        var candidates = new List<ArchiveCandidate>();
        await ScanEachAsync(policy, nowUtc, (candidate, _) =>
        {
            candidates.Add(candidate);
            return Task.CompletedTask;
        }, ct).ConfigureAwait(false);

        return candidates;
    }

    public async Task<int> ScanEachAsync(
        ArchivePolicySpec policy,
        DateTime nowUtc,
        Func<ArchiveCandidate, CancellationToken, Task> onCandidate,
        CancellationToken ct = default)
    {
        if (policy is null) throw new ArgumentNullException(nameof(policy));
        if (onCandidate is null) throw new ArgumentNullException(nameof(onCandidate));

        var count = 0;
        if (_sp is ISharePointFileEnumerator streaming)
        {
            await streaming.EnumerateFilesAsync(policy.ScopeSiteUrl, policy.FolderServerRelativeUrl, async (file, fileCt) =>
            {
                if (await VisitFileAsync(file, policy, nowUtc, onCandidate, fileCt).ConfigureAwait(false))
                    count++;
            }, ct).ConfigureAwait(false);
            return count;
        }

        var files = await _sp.ListFilesAsync(policy.ScopeSiteUrl, policy.FolderServerRelativeUrl, ct).ConfigureAwait(false);
        foreach (var file in files)
        {
            if (await VisitFileAsync(file, policy, nowUtc, onCandidate, ct).ConfigureAwait(false))
                count++;
        }

        return count;
    }

    private static async Task<bool> VisitFileAsync(
        SharePointFileInfo file,
        ArchivePolicySpec policy,
        DateTime nowUtc,
        Func<ArchiveCandidate, CancellationToken, Task> onCandidate,
        CancellationToken ct)
    {
        var reason = Evaluate(file, policy, nowUtc);
        if (reason == null) return false;

        await onCandidate(new ArchiveCandidate { File = file, Reason = reason }, ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>判定单个文件是否为候选；命中返回原因文本，否则返回 null。</summary>
    internal static string? Evaluate(SharePointFileInfo file, ArchivePolicySpec policy, DateTime nowUtc)
    {
        // —— 必须排除 ——
        if (policy.ExcludeProtected && file.IsExcludable) return null;

        // SharePoint 系统路径（_catalogs/_layouts/Forms 表单页/临时锁文件…）：归档会删源，硬排除。
        if (policy.ExcludeSystemPaths && SharePointSystemPathFilter.IsSystemPath(file.ServerRelativeUrl)) return null;

        foreach (var ex in policy.ExcludePaths)
        {
            if (!string.IsNullOrEmpty(ex) && file.ServerRelativeUrl.IndexOf(ex, StringComparison.OrdinalIgnoreCase) >= 0)
                return null;
        }

        // —— 积极条件（全部满足）——
        var reasons = new List<string>();

        // —— 范围（PRD v3 R1/A1）：策略的"文件夹"必须生效 ——
        // 现场事故（2026-09-19 真机 E2E 截图）：FastScan 是按站点扫描的，判定里若不做文件夹过滤，
        // 同站点其它文件夹的文件会被记到"先命中的策略"名下（表现为策略统计的已归档数恒为 0，文件却在被归档）。
        var scopeFolder = (policy.FolderServerRelativeUrl ?? string.Empty).Trim();
        if (scopeFolder.Length > 1 && scopeFolder != "/")
        {
            var folder = scopeFolder.TrimEnd('/');
            var inFolder = file.ServerRelativeUrl.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase)
                           || string.Equals(file.ServerRelativeUrl, folder, StringComparison.OrdinalIgnoreCase);
            if (!inFolder) return null;
            reasons.Add($"在文件夹 {folder} 内");
        }

        if (policy.RecentModifyGuardDays > 0 && (nowUtc - file.ModifiedUtc).TotalDays < policy.RecentModifyGuardDays)
            return null;

        if (policy.LastModifiedDays.HasValue)
        {
            var days = (nowUtc - file.ModifiedUtc).TotalDays;
            if (days < policy.LastModifiedDays.Value) return null;
            reasons.Add($"超过 {policy.LastModifiedDays} 天未修改");
        }

        if (policy.CreatedDays.HasValue)
        {
            var days = (nowUtc - file.CreatedUtc).TotalDays;
            if (days < policy.CreatedDays.Value) return null;
            reasons.Add($"创建超过 {policy.CreatedDays} 天");
        }

        if (policy.MinFileSizeBytes > 0)
        {
            if (file.Length < policy.MinFileSizeBytes) return null;
            reasons.Add($"大于 {policy.MinFileSizeBytes / 1024 / 1024}MB");
        }

        // PRD v3 R1/R2：文件大小上限（0=不限）
        if (policy.MaxFileSizeBytes > 0)
        {
            if (file.Length > policy.MaxFileSizeBytes) return null;
            reasons.Add($"小于 {policy.MaxFileSizeBytes / 1024 / 1024}MB");
        }

        if (policy.IncludeExtensions.Count > 0)
        {
            var ext = Path.GetExtension(file.FileName);
            if (string.IsNullOrEmpty(ext) || !policy.IncludeExtensions.Contains(ext)) return null;
            reasons.Add($"扩展名 {ext}");
        }

        // 需求语义（2026-09-19 现场对齐，用户口径）：
        //  · 策略已指定**文件夹**（含文档库）且**没有任何条件** → 该目录**整目录归档**（"没设置条件就是整个目录要归档"）；
        //  · 策略是整站（未指定文件夹）且没有任何条件 → 仍然返回 null（避免一条策略把整个网站集无差别删源）。
        // 注意：硬排除永远优先——系统路径（_catalogs/_layouts/Forms/临时锁文件）、
        // Record/LegalHold/签出/IRM、排除路径、以及"近 N 天修改保护"在这一步之前都已经拦掉，
        // 所以"整目录归档"不会碰到 SharePoint 自己的系统文件。
        var scopedFolder = (policy.FolderServerRelativeUrl ?? string.Empty).Trim().TrimEnd('/');
        var hasFolderScope = scopedFolder.Length > 1;
        if (reasons.Count == 0)
        {
            if (hasFolderScope) return $"目录 {scopedFolder} 整目录归档（未设置额外条件）";
            return null;
        }
        return string.Join("；", reasons);
    }
}
