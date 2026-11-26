using Archive.Core.Abstractions;
using Archive.Core.Models;
using Archive.Core.Scan;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Monitoring.Infrastructure;
using Monitoring.Infrastructure.Entities;

namespace Monitoring.Worker.Jobs;

/// <summary>
/// 归档候选扫描任务（PRD V1.1 R7：边扫描边归档 + 幂等增量 + 按网站集并行）。
/// 对启用的策略在限定范围扫描文档：
///  - 免审批策略（RequireApproval=false）→ 扫描即入队（archive_item=ArchivePending + archive_job=ArchivePending），Agent 立即领取执行；
///  - 需审批策略 → 仍建 Candidate（审批后建任务），兼容现有审批流；
///  - 幂等即增量：每策略加载已入库 URL 集合（内存判断），已入库一律跳过——不做"modified > watermark"时间过滤
///    （文件 modified 固定而水位持续前进，时间过滤会让"条件随时间满足"（如 LastModifiedDays）的文件被水位永久过滤丢失）；
///    watermark_utc 仅作扫描进度标记（监控展示）；
///  - 按网站集分组 Task.WhenAll 并行，**每组使用独立 DbContext**（EF DbContext 非线程安全，不能跨并行组共享），
///    单站点异常仅记录该站点不中断其他站点。
/// </summary>
public sealed class ArchiveCandidateScanJob
{
    private readonly ISharePointGateway _gateway;
    private readonly string _farmId;
    /// <summary>提供每网站集独立的 DbContext（EF 非线程安全）；为 null 时回退使用传入的 db（单组测试场景）。</summary>
    private readonly IServiceScopeFactory? _scopeFactory;

    /// <summary>可选日志（由宿主注入）。</summary>
    public ILogger? Logger { get; set; }

    public ArchiveCandidateScanJob(ISharePointGateway gateway, string? farmId = null, IServiceScopeFactory? scopeFactory = null)
    {
        _gateway = gateway;
        _farmId = string.IsNullOrWhiteSpace(farmId) ? "SP2019-FARM-01" : farmId!;
        _scopeFactory = scopeFactory;
    }

    public async Task<int> RunAsync(MonitoringDbContext db, DateTime nowUtc, CancellationToken ct = default)
    {
        var policies = await db.ArchivePolicies.Where(p => p.Enabled).ToListAsync(ct);
        var created = 0;

        // PRD V1.1 R7：按网站集分组并行扫描（每网站集一个独立扫描任务 + 独立 DbContext）
        var groups = policies.GroupBy(p => p.ScopeSiteUrl ?? string.Empty).ToList();
        await Task.WhenAll(groups.Select(async group =>
        {
            // EF DbContext 非线程安全：并行组之间禁止共享同一个 db（ChangeTracker.Clear/SaveChanges 竞态会丢数据或抛异常）
            if (_scopeFactory != null)
            {
                using var scope = _scopeFactory.CreateScope();
                var gdb = scope.ServiceProvider.GetRequiredService<MonitoringDbContext>();
                Interlocked.Add(ref created, await ScanGroupAsync(gdb, group, nowUtc, ct));
            }
            else
            {
                Interlocked.Add(ref created, await ScanGroupAsync(db, group, nowUtc, ct));
            }
        }));

        await db.SaveChangesAsync(ct);
        return created;
    }

    private async Task<int> ScanGroupAsync(MonitoringDbContext db, IEnumerable<ArchivePolicy> groupPolicies, DateTime nowUtc, CancellationToken ct)
    {
        var scanner = new ArchiveCandidateScanner(_gateway);
        // 必须是 List<string>，**不能是数组**：.NET 10 编译器会把「数组.Contains(x)」解析成
        // MemoryExtensions.Contains(ReadOnlySpan<T>, T)，EF Core 8 在参数提取阶段翻译不了该重载，直接抛
        //   TypeLoadException: GenericArguments[1], 'System.ReadOnlySpan`1[System.String]' violates the constraint ...
        // 现场表现（2026-09-22）：Worker 的「归档扫描」任务每轮都失败（事件日志只有一句"任务 归档扫描 执行失败"），
        // 中心驱动的候选扫描其实一直没跑成。同款修复在 ArchiveService.FindActiveJobAsync 里已有先例。
        var activeStatuses = new List<string> { "Candidate", "Approved", "ArchivePending", "Archiving", "Archived" };
        var created = 0;

        foreach (var policy in groupPolicies)
        {
            if (string.IsNullOrEmpty(policy.ScopeSiteUrl)) continue;

            // 流式：免审批策略扫描即入队（Agent 立即领取执行）；需审批策略保持 Candidate
            var stream = !policy.RequireApproval;
            var initialStatus = stream ? "ArchivePending" : "Candidate";

            var spec = ToSpec(policy);
            if (string.IsNullOrEmpty(spec.FolderServerRelativeUrl)) continue;

            // 幂等即增量：每策略加载已入库 URL 集合（一次查询，内存判断，零 DB 往返）
            var scanState = await db.ArchiveScanStates.FirstOrDefaultAsync(s => s.PolicyId == policy.Id, ct);
            var knownUrls = (await db.ArchiveItems.AsNoTracking()
                .Where(i => i.PolicyId == policy.Id && activeStatuses.Contains(i.Status))
                .Select(i => i.OriginalUrl).ToListAsync(ct))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (scanState == null)
            {
                scanState = new ArchiveScanState { PolicyId = policy.Id, SiteUrl = policy.ScopeSiteUrl ?? "", ScanStatus = "Running", LastScanStartedUtc = nowUtc };
                db.ArchiveScanStates.Add(scanState);
            }
            else
            {
                scanState.ScanStatus = "Running";
                scanState.LastScanStartedUtc = nowUtc;
                scanState.LastError = null;
            }

            var createdUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var perPolicyCreated = 0;
            try
            {
                var scanned = await scanner.ScanEachAsync(spec, nowUtc, async (c, fileCt) =>
                {
                    if (!createdUrls.Add(c.File.ServerRelativeUrl)) return;
                    // 幂等即增量：已入库 URL 一律跳过（含未修改的旧文件与已归档文件），未入库才入队
                    if (knownUrls.Contains(c.File.ServerRelativeUrl)) return;
                    var archiveId = "ARC-" + nowUtc.ToString("yyyyMMdd") + "-" + Guid.NewGuid().ToString("N").Substring(0, 10);
                    db.ArchiveItems.Add(new ArchiveItem
                    {
                        ArchiveId = archiveId, PolicyId = policy.Id, FarmId = _farmId,
                        SiteUrl = policy.ScopeSiteUrl, WebId = c.File.WebId, ListId = c.File.ListId, ItemId = c.File.ItemId,
                        FileUniqueId = c.File.FileUniqueId, OriginalUrl = c.File.ServerRelativeUrl, FileName = c.File.FileName,
                        FileLength = c.File.Length, ContentType = c.File.ContentType, Author = c.File.Author, Editor = c.File.Editor,
                        CreatedTime = c.File.CreatedUtc, ModifiedTime = c.File.ModifiedUtc, Status = initialStatus,
                        UrlHash = ComputeUrlHash(policy.ScopeSiteUrl, c.File.ServerRelativeUrl)
                    });
                    // 流式：扫描即入队（site_url 冗余，claim 按 site 路由）
                    if (stream)
                        db.ArchiveJobs.Add(new ArchiveJob
                        {
                            JobType = "Archive", ArchiveId = archiveId, Status = "ArchivePending",
                            SiteUrl = policy.ScopeSiteUrl, Priority = 1, RequestedBy = "Worker", RequestedAt = nowUtc, MaxRetry = 3
                        });
                    db.ArchiveEvents.Add(new ArchiveEvent { ArchiveId = archiveId, EventType = "Candidate", Actor = "Worker", Source = "Worker", Message = "扫描命中：" + c.Reason, CreatedAt = nowUtc });
                    if (stream)
                        db.ArchiveEvents.Add(new ArchiveEvent { ArchiveId = archiveId, EventType = "Queued", Actor = "Worker", Source = "Worker", Message = "边扫描边归档：任务已入队", CreatedAt = nowUtc });
                    perPolicyCreated++;
                    if (perPolicyCreated % 500 == 0)
                    {
                        await SaveBatchAsync(db, fileCt);
                    }
                }, ct);

                // 整轮扫描成功 → 推进水位（失败不推进，下轮重扫靠幂等去重兜底）
                // 注意：批次 SaveBatchAsync 的 ChangeTracker.Clear 已把 scanState 分离，需重新 Attach 才持久化
                AttachScanState(db, scanState);
                scanState.ScanStatus = "Idle";
                scanState.LastScanCompletedUtc = nowUtc;
                scanState.ItemsScannedTotal += scanned;      // 扫描文件数（与入队数区分）
                scanState.ItemsQueuedTotal += perPolicyCreated;
                scanState.WatermarkUtc = nowUtc;
                await SaveBatchAsync(db, ct);
                created += perPolicyCreated;
            }
            catch (Exception ex)
            {
                // 单个策略扫描失败不影响其余策略，但留痕便于排查（如路径不存在、网关不可达、唯一索引冲突）
                AttachScanState(db, scanState);
                scanState.ScanStatus = "Failed";
                scanState.LastError = ex.Message;
                try { await SaveBatchAsync(db, ct); } catch { /* 尽力而为 */ }
                Logger?.LogWarning(ex, "归档策略 {PolicyId}「{PolicyName}」候选扫描失败，已跳过", policy.Id, policy.Name);
            }
        }
        return created;
    }

    /// <summary>
    /// 保存一批。捕获 DbUpdateException（如并发双实例扫描撞 ux_archive_item_site_url 唯一索引）：
    /// 整批回滚 + 记录后继续，该批文件下轮重扫（knownUrls 幂等兜底），不让单个冲突拖垮整轮。
    /// </summary>
    private static async Task SaveBatchAsync(MonitoringDbContext db, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // 唯一索引冲突等：丢弃本批未保存的实体（ChangeTracker 状态回滚），下轮重扫
            db.ChangeTracker.Clear();
        }
        db.ChangeTracker.Clear();
    }

    /// <summary>批次 SaveBatchAsync 的 ChangeTracker.Clear 会把 scanState 分离，修改状态/水位前必须重新附加。
    /// 已跟踪（Added/Modified/Unchanged）保持原状态——Added 走 INSERT（首次扫描水位随 INSERT 落库）；
    /// 仅 Detached（批次 Clear 后，行已随批次 INSERT）才 Attach 并置 Modified 走 UPDATE。
    /// 注意：无条件置 Modified 会对未 INSERT 的行发 UPDATE（0 行）→ DbUpdateConcurrencyException（PRD V1.1 R7；review 修复）。</summary>
    private static void AttachScanState(MonitoringDbContext db, ArchiveScanState scanState)
    {
        if (db.Entry(scanState).State == EntityState.Detached)
        {
            db.ArchiveScanStates.Attach(scanState);
            db.Entry(scanState).State = EntityState.Modified;
        }
    }

    /// <summary>幂等键计算：MD5(LOWER(site_url)+'|'+LOWER(original_url))。
    /// 与 sql/34 回填算法一致（HASHBYTES('MD5', nvarchar) 使用 UTF-16LE 字节，故 C# 侧必须用 Encoding.Unicode 而非 UTF8）。</summary>
    internal static byte[]? ComputeUrlHash(string? siteUrl, string? originalUrl)
    {
        if (string.IsNullOrWhiteSpace(siteUrl) || string.IsNullOrWhiteSpace(originalUrl)) return null;
        using var md5 = System.Security.Cryptography.MD5.Create();
        return md5.ComputeHash(System.Text.Encoding.Unicode.GetBytes(siteUrl.ToLowerInvariant() + "|" + originalUrl.ToLowerInvariant()));
    }

    private static ArchivePolicySpec ToSpec(ArchivePolicy p)
    {
        var sitePath = string.IsNullOrWhiteSpace(p.ScopeSiteUrl) ? "/"
            : (Uri.TryCreate(p.ScopeSiteUrl, UriKind.Absolute, out var u) ? u.AbsolutePath : p.ScopeSiteUrl!);
        var folder = string.IsNullOrWhiteSpace(p.FolderPath) ? sitePath
            : (p.FolderPath!.StartsWith("/") ? p.FolderPath : sitePath.TrimEnd('/') + "/" + p.FolderPath);

        var ext = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(p.IncludeExtensions))
            foreach (var e in p.IncludeExtensions!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                ext.Add(e.StartsWith(".") ? e : "." + e);

        var excl = string.IsNullOrWhiteSpace(p.ExcludePaths) ? new List<string>()
            : p.ExcludePaths!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

        return new ArchivePolicySpec
        {
            PolicyId = p.Id, ScopeSiteUrl = p.ScopeSiteUrl ?? "", FolderServerRelativeUrl = folder, ListServerRelativeUrl = folder,
            LastModifiedDays = p.LastModifiedDays, CreatedDays = p.CreatedDays,
            MinFileSizeBytes = (long)(p.MinFileSizeMb ?? 0) * 1024 * 1024,
            MaxFileSizeBytes = (long)(p.MaxFileSizeMb ?? 0) * 1024 * 1024,
            IncludeExtensions = ext, ExcludePaths = excl, ExcludeProtected = true, ExcludeSystemPaths = true, RecentModifyGuardDays = 7
        };
    }
}
