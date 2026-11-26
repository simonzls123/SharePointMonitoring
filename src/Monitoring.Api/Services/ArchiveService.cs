using Archive.Core;
using Archive.Core.Abstractions;
using Archive.Core.Jobs;
using Archive.Core.Models;
using Archive.Core.Access;
using Archive.Core.Scan;
using Archive.Core.SharePoint;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Monitoring.Api.Contracts;
using Monitoring.Domain.Enums;
using Monitoring.Domain.Notifications;
using Monitoring.Infrastructure;
using Monitoring.Infrastructure.Entities;

namespace Monitoring.Api.Services;

/// <summary>
/// 归档/还原闭环服务（设计文档 29.14）。负责策略、候选扫描、审批、任务调度、还原与 Agent 协议。
/// 注入的 ISharePointGateway/IArchiveStorage 在中心演示环境为本地实现；
/// 生产由 Archive.Agent 在 Farm 服务器领取任务后用 SOM 实现执行，再回调 complete/fail。
/// 同时提供 ExecuteJobInProcessAsync 用于单进程端到端演示与集成测试。
/// </summary>
public sealed class ArchiveService
{
    private readonly MonitoringDbContext _db;
    private readonly ISharePointGateway _sp;
    private readonly IArchiveStorage _storage;
    private readonly IClock _clock;
    private readonly AuditService _audit;
    private readonly string _farmId;
    private readonly IConfiguration? _config;
    private readonly string _restoreUrlBase;
    private readonly ArchiveSettingsService? _settings;

    /// <summary>
    /// FastScan 复核落库的进程级门闩（PRD v3 A9/A18）：多台 Agent 并发复核同一站点/同一 URL 时，
    /// "查重 → 建 archive_item/job"必须原子，否则会双插（现场实测双 Agent 时每文件 2 条归档项）。
    /// 部署模型是"单中心"，跨实例场景仍以 url_hash 唯一索引兜底（该索引可能被 sql/34 降级为非唯一）。
    /// </summary>
    private static readonly SemaphoreSlim _scanReviewGate = new(1, 1);

    public ArchiveService(MonitoringDbContext db, ISharePointGateway sp, IArchiveStorage storage, IClock clock, AuditService audit,
        IConfiguration? config = null, ArchiveSettingsService? settings = null)
    {
        _db = db; _sp = sp; _storage = storage; _clock = clock; _audit = audit; _config = config; _settings = settings;
        _farmId = config?["Monitoring:FarmId"] is { Length: > 0 } farm ? farm : "SP2019-FARM-01";
        // 占位快捷方式指向的"用户端还原页"基址（默认前端 hash 路由 /restore；可被存储设置覆盖，部署按实际前端地址配置）
        _restoreUrlBase = config?["Archive:RestoreUrlBase"] is { Length: > 0 } rb ? rb : "http://localhost:5173/#/restore";
    }

    /// <summary>占位快捷方式指向的还原页基址：优先用可在线编辑的存储设置（即时生效），回退构造期默认。</summary>
    private async Task<string> ResolveRestoreUrlBaseAsync()
        => _settings != null ? await _settings.GetRestoreUrlBaseAsync() : _restoreUrlBase;

    private string ResolveShortcutMode()
        => _config?["Archive:ShortcutMode"] is { Length: > 0 } mode ? mode : "RestorePage";

    /// <summary>占位里的“只读打开入口”基址：优先用可在线编辑的存储设置（即时生效），回退构造期配置。</summary>
    private async Task<string?> ResolveOpenUrlBaseAsync()
        => _settings != null
            ? await _settings.GetOpenUrlBaseAsync()
            : (_config?["Archive:OpenUrlBase"] is { Length: > 0 } url ? url : null);

    // —— 策略 ——
    /// <summary>
    /// PRD v3 R1-2：策略列表除字段外还要展示命中数、已归档数、失败数、最近扫描时间与扫描状态。
    /// 统计随 items 一起返回（stats 按 policyId 索引），避免逐行查询。
    /// </summary>
    public async Task<object> GetPoliciesAsync()
    {
        var policies = await _db.ArchivePolicies.OrderByDescending(p => p.Id).ToListAsync();
        var ids = policies.Select(p => p.Id).ToList();
        if (ids.Count == 0) return new { items = policies, stats = Array.Empty<object>() };

        var scans = (await _db.ArchiveScanStates.Where(s => ids.Contains(s.PolicyId)).ToListAsync())
            .ToDictionary(s => s.PolicyId);
        var reviewCounts = (await _db.ArchiveScanItems.Where(s => ids.Contains(s.PolicyId))
                .GroupBy(s => new { s.PolicyId, s.ReviewStatus })
                .Select(g => new { g.Key.PolicyId, g.Key.ReviewStatus, Count = g.Count() })
                .ToListAsync())
            .GroupBy(x => x.PolicyId)
            .ToDictionary(g => g.Key, g => g.ToDictionary(x => x.ReviewStatus, x => x.Count, StringComparer.OrdinalIgnoreCase));
        var itemCounts = (await _db.ArchiveItems.Where(i => i.PolicyId != null && ids.Contains(i.PolicyId.Value))
                .GroupBy(i => new { i.PolicyId, i.Status })
                .Select(g => new { PolicyId = g.Key.PolicyId!.Value, g.Key.Status, Count = g.Count() })
                .ToListAsync())
            .GroupBy(x => x.PolicyId)
            .ToDictionary(g => g.Key, g => g.ToDictionary(x => x.Status, x => x.Count, StringComparer.OrdinalIgnoreCase));

        var stats = policies.Select(p =>
        {
            scans.TryGetValue(p.Id, out var scan);
            reviewCounts.TryGetValue(p.Id, out var reviews);
            itemCounts.TryGetValue(p.Id, out var items);
            return new
            {
                policyId = p.Id,
                scanStatus = scan?.ScanStatus ?? "Idle",
                lastScanAt = scan?.LastScanCompletedUtc ?? scan?.LastScanStartedUtc,
                scanHitCount = reviews?.GetValueOrDefault("Pending") ?? 0,
                verifiedCount = reviews?.GetValueOrDefault("Verified") ?? 0,
                archivedCount = items?.GetValueOrDefault("Archived") ?? 0,
                failedCount = items?.GetValueOrDefault("ArchiveFailed") ?? 0,
                lastScanError = scan?.LastError
            };
        }).ToList();

        return new { items = policies, stats };
    }

    public async Task<ArchivePolicy> CreatePolicyAsync(PolicyRequest req, string actor)
    {
        var p = new ArchivePolicy
        {
            Name = req.Name, ScopeSiteUrl = req.ScopeSiteUrl, FolderPath = req.FolderPath,
            LastModifiedDays = req.LastModifiedDays, MinFileSizeMb = req.MinFileSizeMb,
            IncludeExtensions = req.IncludeExtensions, ExcludePaths = req.ExcludePaths,
            RequireApproval = req.RequireApproval,
            // PRD v3 A22：允许建库时即停用（回滚/演练时先建停用策略，避免立刻产生候选）
            Enabled = req.Enabled ?? true,
            RetentionDays = req.RetentionDays, DispositionAction = req.DispositionAction ?? "None",
            // 自动归档隐含免审批（否则永远停在待审批，无法自动执行）
            AutoArchive = req.AutoArchive,
            // PRD v3 R1–R3 条件全集（此前 DTO 缺字段 → 这些条件保存即丢，真机已复现）
            ScopeListUrl = req.ScopeListUrl, MaxFileSizeMb = req.MaxFileSizeMb,
            CreatedDays = req.CreatedDays, LastAccessDays = req.LastAccessDays,
            AccessWindowDays = req.AccessWindowDays, MaxAccessCountInWindow = req.MaxAccessCountInWindow,
            NeverAccessedOnly = req.NeverAccessedOnly ?? false,
            ScheduleWindow = req.ScheduleWindow, PlaceholderMode = req.PlaceholderMode ?? "ReadOnlyProxy",
            OnlineOpenEnabled = req.OnlineOpenEnabled ?? true,
            CreatedBy = actor, CreatedAt = _clock.UtcNow, UpdatedAt = _clock.UtcNow
        };
        if (p.AutoArchive) p.RequireApproval = false;
        _db.ArchivePolicies.Add(p);
        await _db.SaveChangesAsync();
        await _audit.WriteAsync(actor, "CreateArchivePolicy", "ArchivePolicy", p.Id.ToString(), p.Name);
        return p;
    }

    public async Task<bool> UpdatePolicyAsync(long id, PolicyRequest req, string actor)
    {
        var p = await _db.ArchivePolicies.FirstOrDefaultAsync(x => x.Id == id);
        if (p == null) return false;
        p.Name = req.Name; p.ScopeSiteUrl = req.ScopeSiteUrl; p.FolderPath = req.FolderPath;
        p.LastModifiedDays = req.LastModifiedDays; p.MinFileSizeMb = req.MinFileSizeMb;
        p.IncludeExtensions = req.IncludeExtensions; p.ExcludePaths = req.ExcludePaths;
        p.RequireApproval = req.RequireApproval; p.RetentionDays = req.RetentionDays;
        p.DispositionAction = req.DispositionAction ?? "None"; p.AutoArchive = req.AutoArchive;
        // PRD v3 R1–R3 条件全集：可空字段按"显式传值即覆盖、传 null 即清空"语义直接赋值；
        // 布尔/占位模式这类有默认值的字段按"未传即保持原值"处理（前端始终提交全量，不会误清）。
        p.ScopeListUrl = req.ScopeListUrl; p.MaxFileSizeMb = req.MaxFileSizeMb;
        p.CreatedDays = req.CreatedDays; p.LastAccessDays = req.LastAccessDays;
        p.AccessWindowDays = req.AccessWindowDays; p.MaxAccessCountInWindow = req.MaxAccessCountInWindow;
        p.ScheduleWindow = req.ScheduleWindow;
        if (req.NeverAccessedOnly.HasValue) p.NeverAccessedOnly = req.NeverAccessedOnly.Value;
        if (!string.IsNullOrWhiteSpace(req.PlaceholderMode)) p.PlaceholderMode = req.PlaceholderMode;
        if (req.OnlineOpenEnabled.HasValue) p.OnlineOpenEnabled = req.OnlineOpenEnabled.Value;
        if (p.AutoArchive) p.RequireApproval = false; // 自动归档隐含免审批
        // PRD v3 A22：启停开关（null = 不改动）——停用后 Agent 不再收到该策略、扫描/自动归档均跳过
        if (req.Enabled.HasValue) p.Enabled = req.Enabled.Value;
        p.UpdatedAt = _clock.UtcNow;
        await _db.SaveChangesAsync();
        await _audit.WriteAsync(actor, "UpdateArchivePolicy", "ArchivePolicy", id.ToString(),
            $"{p.Name} enabled={p.Enabled} autoArchive={p.AutoArchive}");
        return true;
    }

    // —— 候选扫描 ——
    public async Task<object?> ScanPolicyAsync(long policyId, string actor)
    {
        var policy = await _db.ArchivePolicies.FirstOrDefaultAsync(p => p.Id == policyId);
        if (policy == null) return null;

        var spec = ToSpec(policy);
        var scanner = new ArchiveCandidateScanner(_sp);
        var nowUtc = _clock.UtcNow;

        // 注意：这里必须用 List<string>，不能用数组。
        // .NET 10 的编译器会把「数组.Contains(x)」解析成 MemoryExtensions.Contains(ReadOnlySpan<T>, T)，
        // EF Core 8 在参数提取阶段无法翻译该重载，会抛：
        //   TypeLoadException: GenericArguments[1], 'System.ReadOnlySpan`1[System.String]' ... violates the constraint
        // （现场实测：扫描策略 500，堆栈落在 ScanPolicyAsync 的这条查询上。）
        var activeStatuses = new List<string> { "Candidate", "Approved", "ArchivePending", "Archiving", "Archived" };

        // PRD V1.1 R7：免审批策略（RequireApproval=false）→ 边扫描边归档（扫描即建任务入队，Agent 立即领取）；
        // 需审批策略保持现状（建 Candidate，审批后建任务）。
        var stream = !policy.RequireApproval;
        var initialStatus = stream ? "ArchivePending" : "Candidate";

        // 增量语义（PRD V1.1 R7）：幂等即增量——加载已入库 URL 集合（一次查询），内存判断跳过已入库，
        // 未入库才入队。不做"modified > watermark 时间过滤"：文件 modified 固定而水位持续前进，
        // 时间过滤会让"条件随时间满足"（如 LastModifiedDays）的文件被水位永久过滤（丢失）。
        // watermark_utc 仅作扫描进度标记（监控展示），不做过滤。
        var scanState = await _db.ArchiveScanStates.FirstOrDefaultAsync(s => s.PolicyId == policyId);
        var knownUrls = (await _db.ArchiveItems.AsNoTracking()
            .Where(i => i.PolicyId == policyId && activeStatuses.Contains(i.Status))
            .Select(i => i.OriginalUrl).ToListAsync())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (scanState == null)
        {
            scanState = new ArchiveScanState { PolicyId = policyId, SiteUrl = policy.ScopeSiteUrl ?? "", ScanStatus = "Running", LastScanStartedUtc = nowUtc };
            _db.ArchiveScanStates.Add(scanState);
        }
        else
        {
            scanState.ScanStatus = "Running";
            scanState.LastScanStartedUtc = nowUtc;
            scanState.LastError = null;
        }

        var created = 0;
        var createdUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var scanned = await scanner.ScanEachAsync(spec, nowUtc, async (c, ct) =>
        {
            if (!createdUrls.Add(c.File.ServerRelativeUrl)) return;
            // 幂等即增量：已入库 URL 一律跳过（含未修改的旧文件与已归档文件），未入库才入队
            if (knownUrls.Contains(c.File.ServerRelativeUrl)) return;
            var archiveId = NewArchiveId();
            _db.ArchiveItems.Add(new ArchiveItem
            {
                ArchiveId = archiveId, PolicyId = policyId, FarmId = _farmId,
                SiteUrl = policy.ScopeSiteUrl, WebId = c.File.WebId, ListId = c.File.ListId, ItemId = c.File.ItemId,
                FileUniqueId = c.File.FileUniqueId, OriginalUrl = c.File.ServerRelativeUrl, FileName = c.File.FileName,
                FileLength = c.File.Length, ContentType = c.File.ContentType, Author = c.File.Author, Editor = c.File.Editor,
                CreatedTime = c.File.CreatedUtc, ModifiedTime = c.File.ModifiedUtc, Status = initialStatus,
                UrlHash = ComputeUrlHash(policy.ScopeSiteUrl, c.File.ServerRelativeUrl)
            });
            // 流式：扫描即入队（site_url 冗余，claim 按 site 路由）
            if (stream)
                _db.ArchiveJobs.Add(new ArchiveJob
                {
                    JobType = "Archive", ArchiveId = archiveId, Status = "ArchivePending",
                    SiteUrl = policy.ScopeSiteUrl, Priority = 1, RequestedBy = actor, RequestedAt = nowUtc, MaxRetry = 3
                });
            _db.ArchiveEvents.Add(new ArchiveEvent { ArchiveId = archiveId, EventType = "Candidate", Actor = actor, Source = "API", Message = "扫描命中：" + c.Reason, CreatedAt = nowUtc });
            if (stream)
                _db.ArchiveEvents.Add(new ArchiveEvent { ArchiveId = archiveId, EventType = "Queued", Actor = actor, Source = "API", Message = "边扫描边归档：任务已入队", CreatedAt = nowUtc });
            created++;
            if (created % 500 == 0)
            {
                await _db.SaveChangesAsync(ct);
                _db.ChangeTracker.Clear();
            }
        });
        await _db.SaveChangesAsync();

        // 水位推进：整轮扫描成功才推进（扫描抛异常时不会到达这里，水位不推进，下轮重扫靠幂等去重兜底）
        // 注意：批次内 ChangeTracker.Clear() 已把 scanState 分离（detached），直接改属性不会持久化——需重新 Attach
        _db.ArchiveScanStates.Attach(scanState);
        _db.Entry(scanState).State = EntityState.Modified;
        scanState.ScanStatus = "Idle";
        scanState.LastScanCompletedUtc = nowUtc;
        scanState.ItemsScannedTotal += scanned;
        scanState.ItemsQueuedTotal += created;
        scanState.WatermarkUtc = nowUtc;
        await _db.SaveChangesAsync();

        await _audit.WriteAsync(actor, "ScanArchivePolicy", "ArchivePolicy", policyId.ToString(), $"scanned={scanned},created={created},stream={stream}");
        return new { scanned, created, stream };
    }

    /// <summary>幂等键计算：MD5(LOWER(site_url)+'|'+LOWER(original_url))。
    /// 与 sql/34 回填算法一致（HASHBYTES('MD5', nvarchar) 使用 UTF-16LE 字节，故 C# 侧必须用 Encoding.Unicode 而非 UTF8）。</summary>
    /// <summary>站点 URL 的"具体程度"（路径长度，根站点最短）。用于访问汇总的归属纠正。</summary>
    private static int SitePathLength(string? siteUrl)
    {
        if (string.IsNullOrWhiteSpace(siteUrl)) return -1;
        try { return new Uri(siteUrl.Trim()).AbsolutePath.TrimEnd('/').Length; }
        catch { return siteUrl!.Trim().TrimEnd('/').Length; }
    }

    internal static byte[]? ComputeUrlHash(string? siteUrl, string? originalUrl)
    {
        if (string.IsNullOrWhiteSpace(siteUrl) || string.IsNullOrWhiteSpace(originalUrl)) return null;
        using var md5 = System.Security.Cryptography.MD5.Create();
        return md5.ComputeHash(System.Text.Encoding.Unicode.GetBytes(siteUrl.ToLowerInvariant() + "|" + originalUrl.ToLowerInvariant()));
    }

    // —— 查询 ——
    public async Task<object> GetItemsAsync(string? status, string? keyword = null)
    {
        var q = _db.ArchiveItems.AsQueryable();
        if (!string.IsNullOrWhiteSpace(status)) q = q.Where(i => i.Status == status);
        if (!string.IsNullOrWhiteSpace(keyword))
        {
            var k = keyword.Trim();
            q = q.Where(i => i.ArchiveId.Contains(k)
                          || (i.FileName != null && i.FileName.Contains(k))
                          || (i.OriginalUrl != null && i.OriginalUrl.Contains(k)));
        }
        // 现场 bug（2026-09-20）：原来是 `OrderByDescending(ArchiveId).Take(500)`。
        // 归档 ID 是字符串，ARC-R6-* / ARC-A12-* 这类排在 ARC-2026xxxx-* 之前，
        // 一旦库里超过 500 条，**刚归档的文件就被挤出前 500，UI（只加载这 500 条）里搜不到**。
        // 改为按归档时间倒序：最新归档的一定在最前面；同时支持 keyword 服务端过滤。
        var items = await q
            .OrderByDescending(i => i.ArchivedAt)
            .ThenByDescending(i => i.ModifiedTime)
            .ThenByDescending(i => i.ArchiveId)
            .Take(500)
            .ToListAsync();
        return new { total = items.Count, items };
    }

    public async Task<ArchiveItem?> GetItemAsync(string archiveId)
        => await _db.ArchiveItems.FirstOrDefaultAsync(i => i.ArchiveId == archiveId);

    public Task<bool> UserCanReadArchiveAsync(ArchiveItem item, string userLogin)
        => _sp.UserHasAccessAsync(item.SiteUrl ?? "", item.OriginalUrl ?? "", userLogin);

    public async Task<object?> GetJobAsync(long id)
        => await _db.ArchiveJobs.FirstOrDefaultAsync(j => j.Id == id);

    // —— 审批与任务 ——
    public async Task<bool> ApproveAsync(string archiveId, string actor)
    {
        var item = await _db.ArchiveItems.FirstOrDefaultAsync(i => i.ArchiveId == archiveId);
        if (item == null) return false;
        TransitionItem(item, ArchiveItemStatus.Approved);
        _db.ArchiveEvents.Add(Event(archiveId, null, "Approved", actor, "API", "审批通过"));
        await _db.SaveChangesAsync();
        await _audit.WriteAsync(actor, "ApproveArchive", "ArchiveItem", archiveId, null);
        return true;
    }

    /// <summary>批量审批（专业产品支持对扫描结果一次性处理成千上万候选）。返回成功/失败明细。</summary>
    public async Task<object> BatchApproveAsync(IEnumerable<string> archiveIds, string actor)
    {
        var ids = archiveIds.Distinct().ToList();
        var items = await _db.ArchiveItems.Where(i => ids.Contains(i.ArchiveId)).ToListAsync();
        var approved = new List<string>();
        var failed = new List<object>();
        foreach (var item in items)
        {
            try
            {
                TransitionItem(item, ArchiveItemStatus.Approved);
                _db.ArchiveEvents.Add(Event(item.ArchiveId, null, "Approved", actor, "API", "批量审批通过"));
                approved.Add(item.ArchiveId);
            }
            catch (Exception ex) { failed.Add(new { archiveId = item.ArchiveId, reason = ex.Message }); }
        }
        var missing = ids.Where(id => items.All(i => i.ArchiveId != id)).ToList();
        await _db.SaveChangesAsync();
        await _audit.WriteAsync(actor, "BatchApproveArchive", "ArchiveItem", null, $"approved={approved.Count},failed={failed.Count},missing={missing.Count}");
        return new { approved, failed, missing };
    }

    /// <summary>批量创建归档任务（对已审批项一次性下发）。</summary>
    public async Task<object> BatchCreateJobAsync(IEnumerable<string> archiveIds, string actor)
    {
        var ids = archiveIds.Distinct().ToList();
        var items = await _db.ArchiveItems.Where(i => ids.Contains(i.ArchiveId)).ToListAsync();
        var jobs = new List<object>();
        var failed = new List<object>();
        foreach (var item in items)
        {
            try
            {
                var active = await FindActiveJobAsync(item.ArchiveId, "Archive");
                if (active != null) { jobs.Add(new { item.ArchiveId, job = active }); continue; }
                TransitionItem(item, ArchiveItemStatus.ArchivePending);
                // PRD v3 R6/A9：Agent 按 SiteUrls 领取任务（claim 按 site_url 过滤）。
                // 现场实测（2026-09-22）：手工"批量归档"建的任务漏了 site_url，
                // 按站点绑定的 Agent 永远领不到 → 任务卡在 ArchivePending。
                // 与扫描/复核路径（SiteUrl = policy.ScopeSiteUrl / row.SiteUrl）以及还原路径保持一致。
                var job = new ArchiveJob
                {
                    JobType = "Archive", ArchiveId = item.ArchiveId, Status = "ArchivePending",
                    SiteUrl = item.SiteUrl, RequestedBy = actor, RequestedAt = _clock.UtcNow
                };
                _db.ArchiveJobs.Add(job);
                _db.ArchiveEvents.Add(Event(item.ArchiveId, null, "ArchivePending", actor, "API", "批量创建归档任务"));
                jobs.Add(new { item.ArchiveId, job });
            }
            catch (Exception ex) { failed.Add(new { archiveId = item.ArchiveId, reason = ex.Message }); }
        }
        await _db.SaveChangesAsync();
        await _audit.WriteAsync(actor, "BatchCreateArchiveJob", "ArchiveItem", null, $"created={jobs.Count},failed={failed.Count}");
        return new { created = jobs.Select(j => ((dynamic)j).ArchiveId), failed };
    }

    /// <summary>
    /// 去重核算 + 保留到期计算：归档完成后调用。
    /// - 按内容 SHA256 维护单实例索引（archive_content_ref），首见建索引、再见增引用计数并标记副本。
    /// - 按策略 RetentionDays 计算 ExpireAt。
    /// </summary>
    private async Task ApplyDedupAndExpiryAsync(ArchiveItem item)
    {
        if (item.PolicyId is long pid)
        {
            var policy = await _db.ArchivePolicies.FindAsync(pid);
            if (policy?.RetentionDays is int days && days > 0)
                item.ExpireAt = (item.ArchivedAt ?? _clock.UtcNow).AddDays(days);
        }

        if (!string.IsNullOrEmpty(item.Sha256))
        {
            var refRow = await _db.ArchiveContentRefs.FindAsync(item.Sha256);
            if (refRow == null)
            {
                _db.ArchiveContentRefs.Add(new ArchiveContentRef
                {
                    Sha256 = item.Sha256!, CanonicalArchiveId = item.ArchiveId, CanonicalStoragePath = item.StoragePath,
                    FileLength = item.FileLength, RefCount = 1, FirstSeenAt = _clock.UtcNow, LastSeenAt = _clock.UtcNow
                });
            }
            else
            {
                var referenced = await _storage.ReferenceContentAsync(item.ArchiveId, refRow.CanonicalArchiveId);
                refRow.RefCount++;
                refRow.LastSeenAt = _clock.UtcNow;
                item.IsDeduplicated = referenced;
                if (referenced)
                {
                    item.StoragePath = _storage.GetStoragePath(item.ArchiveId);
                    var manifest = await _storage.ReadManifestAsync(item.ArchiveId);
                    if (manifest != null)
                    {
                        manifest.StoragePath = item.StoragePath;
                        await _storage.WriteManifestAsync(manifest);
                    }
                }
            }
        }
    }

    /// <summary>归档成效报表（对标 AvePoint/ShareGate 仪表盘）：归档总量、释放空间、去重节省、按策略/站点汇总、到期统计。</summary>
    public async Task<object> GetSummaryAsync()
    {
        var archived = _db.ArchiveItems.AsNoTracking().Where(i => i.Status == "Archived");
        var archivedCount = await archived.CountAsync();
        var totalBytes = await archived.SumAsync(i => (long?)i.FileLength) ?? 0;
        var byPolicy = await archived.GroupBy(i => i.PolicyId)
            .Select(g => new { policyId = g.Key, count = g.Count(), bytes = g.Sum(i => i.FileLength) })
            .OrderByDescending(x => x.bytes).ToListAsync();
        var bySite = await archived.GroupBy(i => i.SiteUrl)
            .Select(g => new { siteUrl = g.Key, count = g.Count(), bytes = g.Sum(i => i.FileLength) })
            .OrderByDescending(x => x.bytes).ToListAsync();
        var statusCounts = await _db.ArchiveItems.AsNoTracking().GroupBy(i => i.Status)
            .Select(g => new { status = g.Key, count = g.Count() }).ToListAsync();

        // 去重核算：节省空间 = Σ (引用数-1) × 内容大小（仅统计真实检测到的重复内容，避免对未建索引的存量数据误报）
        var uniqueBytes = await _db.ArchiveContentRefs.AsNoTracking().SumAsync(r => (long?)r.FileLength) ?? 0;
        var dedupCopies = await archived.CountAsync(i => i.IsDeduplicated);
        var dedupSavedBytes = await archived.Where(i => i.IsDeduplicated).SumAsync(i => (long?)i.FileLength) ?? 0;

        // 到期统计
        var now = _clock.UtcNow;
        var expiringSoon = await archived.CountAsync(i => i.ExpireAt != null && i.ExpireAt <= now.AddDays(30) && i.ExpireAt > now);
        var expired = await archived.CountAsync(i => i.ExpireAt != null && i.ExpireAt <= now && i.LegalHoldUntil == null);
        var onLegalHold = await archived.CountAsync(i => i.LegalHoldUntil != null && i.LegalHoldUntil > now);

        var policyNames = await _db.ArchivePolicies.ToDictionaryAsync(p => p.Id, p => p.Name);
        double Gb(long b) => Math.Round(b / (1024d * 1024 * 1024), 2);

        return new
        {
            archivedCount,
            archivedBytes = totalBytes,
            archivedGb = Gb(totalBytes),
            reclaimedSourceGb = Gb(totalBytes),
            uniqueContentGb = Gb(uniqueBytes),
            dedupCopies,
            dedupSavedGb = Gb(dedupSavedBytes),
            expiringSoon, expired, onLegalHold,
            byPolicy = byPolicy.Select(x => new { x.policyId, policyName = x.policyId.HasValue && policyNames.TryGetValue(x.policyId.Value, out var n) ? n : null, x.count, gb = Gb(x.bytes) }),
            bySite,
            statusCounts
        };
    }

    public async Task<ArchiveJob?> CreateArchiveJobAsync(string archiveId, string actor)
    {
        var item = await _db.ArchiveItems.FirstOrDefaultAsync(i => i.ArchiveId == archiveId);
        if (item == null) return null;
        var active = await FindActiveJobAsync(archiveId, "Archive");
        if (active != null) return active;
        TransitionItem(item, ArchiveItemStatus.ArchivePending);
        // 同 BatchCreateJobAsync：必须带 site_url，否则按站点绑定的 Agent 领不到（现场实测）
        var job = new ArchiveJob
        {
            JobType = "Archive", ArchiveId = archiveId, Status = "ArchivePending",
            SiteUrl = item.SiteUrl, RequestedBy = actor, RequestedAt = _clock.UtcNow
        };
        _db.ArchiveJobs.Add(job);
        _db.ArchiveEvents.Add(Event(archiveId, null, "ArchivePending", actor, "API", "已创建归档任务"));
        await _db.SaveChangesAsync();
        await _audit.WriteAsync(actor, "CreateArchiveJob", "ArchiveItem", archiveId, null);
        return job;
    }

    public async Task<(bool ok, string? error, ArchiveJob? job)> RequestRestoreAsync(string archiveId, string actor, string? conflictMode)
    {
        var item = await _db.ArchiveItems.FirstOrDefaultAsync(i => i.ArchiveId == archiveId);
        if (item == null) return (false, "归档项不存在", null);
        // 现场缺陷（2026-09-22）：只允许 Archived 发起还原，导致**一次还原失败（RestoreFailed）后
        // 该项永久无法重试**——运维只能改库。实测 ARC-20260922-dbf014335a 因当时归档根仍在本地盘、
        // 还原时解析不到路径而失败；修好存储根回退链后，同一项仍被这条状态闸门挡住。
        // 还原失败是可重试的瞬时/环境类错误（存储暂不可用、路径解析、权限抖动），因此放行重试；
        // 已还原（Restored）仍不允许重复发起，避免误覆盖用户后续编辑过的文件。
        if (item.Status != "Archived" && item.Status != "RestoreFailed")
            return (false, "当前状态不允许还原", null);

        // 还原前校验当前用户对目标库访问权限（设计文档 29.11）
        var hasAccess = await _sp.UserHasAccessAsync(item.SiteUrl ?? "", item.OriginalUrl ?? "", actor);
        if (!hasAccess)
        {
            await _audit.WriteAsync(actor, "RestoreDenied", "ArchiveItem", archiveId, "无访问权限");
            return (false, "用户无目标库访问权限", null);
        }

        var active = await FindActiveJobAsync(archiveId, "Restore");
        if (active != null) return (true, null, active);
        TransitionItem(item, ArchiveItemStatus.RestoreRequested);
        // PRD v3 R6/A9：Agent 按 SiteUrls 领取任务（claim 按 site_url 过滤）。还原任务必须带上 site_url，
        // 否则按站点绑定的 Agent 永远领不到该任务（现场 E2E 实测：还原一直停在 RestoreRequested、claim_version=0）。
        var job = new ArchiveJob
        {
            JobType = "Restore", ArchiveId = archiveId, Status = "RestoreRequested",
            SiteUrl = item.SiteUrl, RequestedBy = actor, RequestedAt = _clock.UtcNow, TargetOverridePath = conflictMode
        };
        _db.ArchiveJobs.Add(job);
        _db.ArchiveEvents.Add(Event(archiveId, null, "RestoreRequested", actor, "API", "用户发起还原"));
        await _db.SaveChangesAsync();
        await _audit.WriteAsync(actor, "RequestRestore", "ArchiveItem", archiveId, null);
        return (true, null, job);
    }

    // —— Archive Agent 协议 ——
    // —— PRD v3 R4/R5：FastScan（内容库直读发现）+ SOM 复核闸门 ——

    /// <summary>把某网站集的启用策略下发给 Agent（策略唯一真相源仍在中心配置页）。</summary>
    public async Task<object> GetAgentPoliciesAsync(string? siteUrl)
    {
        var site = (siteUrl ?? string.Empty).Trim();
        var query = _db.ArchivePolicies.Where(p => p.Enabled);
        if (site.Length > 0) query = query.Where(p => p.ScopeSiteUrl == site);
        var rows = await query.OrderBy(p => p.Id).ToListAsync();
        return new
        {
            siteUrl = site,
            generatedAt = _clock.UtcNow,
            policies = rows.Select(p => new AgentPolicyDto(
                p.Id, p.Name, p.ScopeSiteUrl, p.FolderPath, p.ScopeListUrl,
                p.LastModifiedDays, p.CreatedDays, p.LastAccessDays, p.AccessWindowDays, p.MaxAccessCountInWindow,
                p.NeverAccessedOnly, p.MinFileSizeMb, p.MaxFileSizeMb, p.IncludeExtensions, p.ExcludePaths,
                // ExcludeProtected / ExcludeSystemPaths 目前是硬保护（策略不可放开），下发时恒为 true
                true, true, p.RequireApproval, p.AutoArchive, p.RetentionDays)).ToList()
        };
    }

    /// <summary>
    /// FastScan 结果批次入库（PRD v3 R4）。幂等键 = runId + 规范化 URL；
    /// 只收文件（Type=0），并同步扫描状态供前端观测。
    /// </summary>
    public async Task<(string Kind, object? Payload)> UploadFastScanAsync(FastScanUploadRequest req)
    {
        var policy = await _db.ArchivePolicies.FirstOrDefaultAsync(p => p.Id == req.PolicyId);
        if (policy == null) return ("PolicyNotFound", null);
        if (!SiteMatches(policy.ScopeSiteUrl, req.SiteUrl)) return ("SiteMismatch", null);

        var items = req.Items ?? new List<FastScanItemDto>();
        var now = _clock.UtcNow;
        var accepted = 0; var duplicates = 0; var rejected = 0;
        var accessRejected = 0; var accessInsufficient = 0;

        // PRD v3 R3：访问热度条件在中心侧判定（访问数据汇聚在中心，Agent 侧不持有）
        var accessSpec = new AccessConditionSpec
        {
            LastAccessDays = policy.LastAccessDays,
            AccessWindowDays = policy.AccessWindowDays,
            MaxAccessCountInWindow = policy.MaxAccessCountInWindow,
            NeverAccessedOnly = policy.NeverAccessedOnly
        };
        var hasAccessCondition = accessSpec.HasAny;

        if (items.Count > 0)
        {
            var urls = new List<string>(items.Count);
            foreach (var it in items) urls.Add(FastScanPath.Compose(req.SiteUrl, it.DirName, it.LeafName));
            var existing = (await _db.ArchiveScanItems
                    .Where(x => x.RunId == req.RunId && urls.Contains(x.FullUrlNorm))
                    .Select(x => x.FullUrlNorm).ToListAsync())
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            DateTime? trustedSince = null;
            var accessMap = new Dictionary<string, DocAccessSummaryEntity>(StringComparer.OrdinalIgnoreCase);
            if (hasAccessCondition)
            {
                trustedSince = await _db.AccessCollectorStates
                    .Where(s => s.SiteUrl == req.SiteUrl && s.TrustedSinceUtc != null)
                    .MaxAsync(s => (DateTime?)s.TrustedSinceUtc);
                var keys = urls.Select(AccessUrlNormalizer.Normalize)
                    .Where(k => k.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (keys.Count > 0)
                    accessMap = (await _db.DocAccessSummaries.Where(x => keys.Contains(x.DocUrlNorm)).ToListAsync())
                        .ToDictionary(x => x.DocUrlNorm, StringComparer.OrdinalIgnoreCase);
            }

            foreach (var it in items)
            {
                var url = FastScanPath.Compose(req.SiteUrl, it.DirName, it.LeafName);
                if (it.Type != 0 || url.Length == 0) { rejected++; continue; }   // 文件夹/文档集不入候选
                if (!seen.Add(url) || existing.Contains(url)) { duplicates++; continue; }

                var hitReason = it.HitReason;
                if (hasAccessCondition)
                {
                    accessMap.TryGetValue(AccessUrlNormalizer.Normalize(url), out var sumRow);
                    var summary = sumRow == null ? null : new DocAccessSummary
                    {
                        SiteUrl = sumRow.SiteUrl, DocUrlNorm = sumRow.DocUrlNorm,
                        LastAccessUtc = sumRow.LastAccessUtc, LastViewUtc = sumRow.LastViewUtc, LastWriteUtc = sumRow.LastWriteUtc,
                        AccessCount30d = sumRow.AccessCount30d, AccessCount180d = sumRow.AccessCount180d, AccessCount365d = sumRow.AccessCount365d
                    };
                    var decision = AccessConditionEvaluator.Evaluate(accessSpec, summary, now, trustedSince);
                    if (decision.Kind == AccessDecisionKind.InsufficientData) { accessInsufficient++; continue; }
                    if (decision.Kind == AccessDecisionKind.NoMatch) { accessRejected++; continue; }
                    hitReason = (hitReason ?? string.Empty) + "；访问：" + decision.Reason;
                }

                _db.ArchiveScanItems.Add(new ArchiveScanItem
                {
                    RunId = req.RunId, PolicyId = req.PolicyId, SiteUrl = req.SiteUrl,
                    DirName = it.DirName, LeafName = it.LeafName, FullUrlNorm = url,
                    FileLength = it.Length, ModifiedUtc = it.ModifiedUtc, CreatedUtc = it.CreatedUtc,
                    HitReason = hitReason, ReviewStatus = "Pending", CreatedAt = now
                });
                accepted++;
            }
        }

        var state = await _db.ArchiveScanStates.FirstOrDefaultAsync(s => s.PolicyId == req.PolicyId);
        if (state == null)
        {
            state = new ArchiveScanState
            {
                PolicyId = req.PolicyId, SiteUrl = policy.ScopeSiteUrl ?? "",
                ScanStatus = "Running", LastScanStartedUtc = now
            };
            _db.ArchiveScanStates.Add(state);
        }
        // Agent 上报一轮候选 = 该策略**这一轮扫描已经完成**（NextPageToken 是进度水位）。
        //
        // 现场缺陷（2026-09-22）：这里原来写的是 ScanStatus="Running" 且 LastScanStartedUtc **只在首次**赋值，
        // 于是"每分钟都在正常上报"的健康策略，其"已运行时长"会一直涨：
        //   60 分钟后 → Yellow「归档扫描停滞」、180 分钟后 → Red（现场策略 56/57/62 就是这样）
        // 正确语义是"以最近一次进度为准"：Agent 还在上报 → 视为有进度（不报警）；
        // Agent/站点停了不再上报 → 时间自然变旧 → 到阈值报警（这才是真停滞）。
        state.ScanStatus = "Idle";
        state.LastScanStartedUtc = now;
        state.LastScanCompletedUtc = now;
        state.ItemsScannedTotal += items.Count;
        state.ItemsQueuedTotal += accepted;
        if (!string.IsNullOrWhiteSpace(req.WatermarkDirName))
            state.NextPageToken = (req.WatermarkDirName + "/" + req.WatermarkLeafName).Trim('/');
        await _db.SaveChangesAsync();
        return ("Ok", new { accepted, duplicates, rejected, accessRejected, accessInsufficient });
    }

    /// <summary>
    /// SOM 复核结果（PRD v3 R5）：只有 Verified 才允许建 archive_item/archive_job——这是"数据库发现"与"删源"之间的闸门。
    /// 免审批/自动归档策略复核通过即入队；需审批策略只建 Candidate。
    /// </summary>
    public async Task<(string Kind, object? Payload)> SubmitScanReviewAsync(ScanReviewRequest req)
    {
        var rows = await _db.ArchiveScanItems.Where(x => x.RunId == req.RunId).ToListAsync();
        var byUrl = rows.ToDictionary(r => r.FullUrlNorm, StringComparer.OrdinalIgnoreCase);
        var now = _clock.UtcNow;
        var policies = new Dictionary<long, ArchivePolicy>();
        int verified = 0, rejected = 0, queued = 0, missing = 0, duplicates = 0;

        // PRD v3 A9/A18：多台 Agent 同时对同一站点做 FastScan 时，各自带自己的 runId（scan_item 是"每轮一次"语义），
        // 但"复核通过 → 建 archive_item/job"必须跨 run 幂等。原先的"先查后插"在并发下会双插：
        // 现场实测（2026-09-19，双 Agent）同一文件产生 2 条归档项（一条 Archived、一条 ArchiveFailed），
        // 且该库的 url_hash 唯一索引已被 sql/34 的重复键保护降级为非唯一，挡不住。
        // 因此这里用进程级门闩把"判定 + 落库"串行化（PRD 的部署模型是单中心），并在批次内/跨批次都按 URL 去重。
        await _scanReviewGate.WaitAsync();
        try
        {
          var queuedUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
          foreach (var d in req.Decisions ?? new List<ScanReviewDecisionDto>())
          {
            if (string.IsNullOrWhiteSpace(d.Url) || !byUrl.TryGetValue(d.Url, out var row)) { missing++; continue; }

            if (!string.Equals(d.Status, "Verified", StringComparison.OrdinalIgnoreCase))
            {
                row.ReviewStatus = "Rejected";
                row.ReviewError = d.Error;
                rejected++;
                continue;
            }

            row.ReviewStatus = "Verified";
            row.ReviewError = null;
            verified++;

            if (!policies.TryGetValue(row.PolicyId, out var policy))
            {
                policy = await _db.ArchivePolicies.FirstOrDefaultAsync(p => p.Id == row.PolicyId);
                if (policy != null) policies[row.PolicyId] = policy;
            }
            if (policy == null) continue;

            // 幂等（现场缺陷修复 2026-09-19，大站点 14 万行真机复现）：
            //   ① 同一策略 + 同一 URL 已有候选/归档项 → 跳过（同策略不重复建，多 Agent 并发也拦得住）；
            //   ② 任何策略下该 URL 已经"在归档/已归档"（Approved/ArchivePending/Archiving/Archived）→ 跳过；
            //   ③ **"另一个策略留下的 Candidate"不再当作挡板**：候选≠会归档（策略 A 若开着审批，
            //      候选可能永远停在待审批），此时命中同一文件的自动归档策略 B 会被永久卡死——
            //      真机复现：站点 12 个 50MB 文件先被"5–12MB 待审批"策略扫成候选（因 max 条件当时丢失），
            //      随后"≥40MB 自动归档"策略复核通过 24 次全部被判 duplicates，归档数恒为 0。
            //   ④ 兜底一样按 url_hash（大小写/编码差异也拦得住）。
            var hash = ComputeUrlHash(row.SiteUrl, row.FullUrlNorm);
            // 内存侧判断，但同样用 List（见 FindActiveJobAsync 的注释：.NET 10 下"数组.Contains"会绑到 span 重载）
            var archiveInFlight = new List<string> { "Approved", "ArchivePending", "Archiving", "Archived" };
            var duplicatesByUrl = await _db.ArchiveItems
                .Where(i => (i.SiteUrl == row.SiteUrl && i.OriginalUrl == row.FullUrlNorm) || i.UrlHash == hash)
                .ToListAsync();
            var exists = duplicatesByUrl.Any(i =>
                archiveInFlight.Contains(i.Status) || (i.PolicyId == row.PolicyId && i.Status == "Candidate"));
            if (exists || !queuedUrls.Add(row.SiteUrl + "|" + row.FullUrlNorm)) { duplicates++; continue; }

            // 收编其它策略遗留的同 URL 候选：它们不会自己推进，留着还会让管理员误审批后去归档一个占位文件。
            foreach (var stale in duplicatesByUrl.Where(i => i.Status == "Candidate" && i.PolicyId != row.PolicyId))
            {
                stale.Status = "Superseded";
                _db.ArchiveEvents.Add(Event(stale.ArchiveId, null, "Superseded", req.AgentId, "Agent",
                    $"同一文件已由策略 {row.PolicyId} 接管归档（原候选策略 {stale.PolicyId} 未推进）"));
            }

            var stream = !policy.RequireApproval || policy.AutoArchive;
            var archiveId = NewArchiveId();
            _db.ArchiveItems.Add(new ArchiveItem
            {
                ArchiveId = archiveId, PolicyId = row.PolicyId, FarmId = _farmId,
                SiteUrl = row.SiteUrl, WebId = row.WebId, ListId = row.ListId,
                OriginalUrl = row.FullUrlNorm, FileName = row.LeafName,
                FileLength = row.FileLength, CreatedTime = row.CreatedUtc, ModifiedTime = row.ModifiedUtc,
                Status = stream ? "ArchivePending" : "Candidate",
                UrlHash = ComputeUrlHash(row.SiteUrl, row.FullUrlNorm)
            });
            if (stream)
                _db.ArchiveJobs.Add(new ArchiveJob
                {
                    JobType = "Archive", ArchiveId = archiveId, Status = "ArchivePending",
                    SiteUrl = row.SiteUrl, Priority = 1, RequestedBy = req.AgentId, RequestedAt = now, MaxRetry = 3
                });
            _db.ArchiveEvents.Add(Event(archiveId, null, "Verified", req.AgentId, "Agent", "SOM 复核通过：" + (row.HitReason ?? "")));
            if (stream) _db.ArchiveEvents.Add(Event(archiveId, null, "Queued", req.AgentId, "Agent", "复核后入队归档"));
            row.ReviewStatus = "Queued";
            queued++;
          }
          await _db.SaveChangesAsync();
        }
        finally { _scanReviewGate.Release(); }
        return ("Ok", new { verified, rejected, queued, missing, duplicates });
    }

    private static bool SiteMatches(string? a, string? b)
        => string.Equals((a ?? string.Empty).Trim().TrimEnd('/'), (b ?? string.Empty).Trim().TrimEnd('/'),
            StringComparison.OrdinalIgnoreCase);

    // —— PRD v3 R3：访问热度（采集组件上报 + 健康度 + 单文档查询）——

    /// <summary>
    /// 采集组件上报访问汇总（幂等 upsert）。合并语义：last* 取较晚、窗口计数取较大、sources 取并集。
    /// 采用"取大"而不是相加，避免同一份日志被重复采集时把次数算重（采集组件按窗口整体重算）。
    /// </summary>
    public async Task<object> PushAccessSummariesAsync(AccessPushRequest req)
    {
        var now = _clock.UtcNow;
        var site = (req.SiteUrl ?? string.Empty).Trim();
        var source = string.IsNullOrWhiteSpace(req.Source) ? "IIS" : req.Source!.Trim().ToUpperInvariant();
        var key = $"{req.CollectorId}|{site}|{source}";

        var state = await _db.AccessCollectorStates.FirstOrDefaultAsync(x => x.CollectorKey == key);
        if (state == null)
        {
            state = new AccessCollectorStateEntity
            { CollectorKey = key, CollectorId = req.CollectorId, SiteUrl = site, Source = source };
            _db.AccessCollectorStates.Add(state);
        }
        if (req.WatermarkUtc.HasValue && (state.WatermarkUtc == null || req.WatermarkUtc > state.WatermarkUtc))
            state.WatermarkUtc = req.WatermarkUtc;
        if (req.TrustedSinceUtc.HasValue && (state.TrustedSinceUtc == null || req.TrustedSinceUtc < state.TrustedSinceUtc))
            state.TrustedSinceUtc = req.TrustedSinceUtc;   // 可信起点取更早（覆盖更长的历史）
        state.LastOkUtc = now;
        state.LastError = req.LastError;

        var items = req.Items ?? new List<AccessSummaryDto>();
        var keys = new List<string>(items.Count);
        foreach (var it in items)
        {
            var norm = AccessUrlNormalizer.Normalize(it.DocUrl);
            if (norm.Length > 0) keys.Add(norm);
        }
        var existing = keys.Count == 0
            ? new Dictionary<string, DocAccessSummaryEntity>(StringComparer.OrdinalIgnoreCase)
            : (await _db.DocAccessSummaries.Where(x => keys.Contains(x.DocUrlNorm)).ToListAsync())
                .ToDictionary(x => x.DocUrlNorm, StringComparer.OrdinalIgnoreCase);

        int inserted = 0, updated = 0, skipped = 0;
        foreach (var it in items)
        {
            var norm = AccessUrlNormalizer.Normalize(it.DocUrl);
            if (norm.Length == 0) { skipped++; continue; }
            if (!existing.TryGetValue(norm, out var row))
            {
                row = new DocAccessSummaryEntity { DocUrlNorm = norm, SiteUrl = site };
                _db.DocAccessSummaries.Add(row);
                existing[norm] = row;
                inserted++;
            }
            else updated++;

            // 归属取"更具体"的站点：历史数据/早期配置下根站点先上报时，会把所有文档都算到根站点
            // （现场 2026-09-22：`/sites/archtest01/...` 全被记到 http://…/ 上）。
            // 采集器现已按路径归属，这里用"路径更长者胜出"把归属纠正过来 —— 幂等、与上报顺序无关。
            if (string.IsNullOrWhiteSpace(row.SiteUrl) || SitePathLength(site) > SitePathLength(row.SiteUrl))
                row.SiteUrl = site;
            row.LastAccessUtc = Max(row.LastAccessUtc, it.LastAccessUtc);
            row.LastViewUtc = Max(row.LastViewUtc, it.LastViewUtc);
            row.LastWriteUtc = Max(row.LastWriteUtc, it.LastWriteUtc);
            row.AccessCount30d = Math.Max(row.AccessCount30d, it.AccessCount30d);
            row.AccessCount180d = Math.Max(row.AccessCount180d, it.AccessCount180d);
            row.AccessCount365d = Math.Max(row.AccessCount365d, it.AccessCount365d);
            row.Sources = MergeSources(row.Sources, source);
            row.UpdatedAt = now;
        }
        await _db.SaveChangesAsync();
        return new { site, source, inserted, updated, skipped, watermarkUtc = state.WatermarkUtc, trustedSinceUtc = state.TrustedSinceUtc };
    }

    public async Task<object> GetAccessCollectorHealthAsync()
    {
        var rows = await _db.AccessCollectorStates.OrderByDescending(s => s.LastOkUtc).Take(200).ToListAsync();
        return new
        {
            generatedAt = _clock.UtcNow,
            collectors = rows.Select(s => new
            {
                collectorId = s.CollectorId, siteUrl = s.SiteUrl, source = s.Source,
                watermarkUtc = s.WatermarkUtc, trustedSinceUtc = s.TrustedSinceUtc,
                lastOkUtc = s.LastOkUtc, lastError = s.LastError,
                healthy = s.LastOkUtc.HasValue && (_clock.UtcNow - s.LastOkUtc.Value).TotalHours < 24
            })
        };
    }

    /// <summary>
    /// 用户级访问热度上报（IIS 口径"谁看了哪个文档"）→ upsert `sp_view_access`。
    ///
    /// 现场缺口（2026-09-22）：`sp_view_access` 只由 SharePoint 审计 View 事件产生，
    /// 而现场实测直接下载/预览**不产生 View 审计** → 表长期为空、"访问热度"页签永久空态。
    /// IIS 日志里有认证用户名（cs-username），由 Access.Collector 按 用户+文档+天 聚合并上报。
    ///
    /// 幂等与合并：组键与审计口径**完全一致**（ViewAccessKeys.GroupKey = siteId|user|doc|yyyyMMdd），
    /// 因此两个来源写同一行、计数累加而不是各写一份；siteId 由中心按站点 URL 反查 site_collection.sp_id
    /// （农场盘点会写入），查不到时退化为 Guid.Empty（不影响按用户/文档/日期查询）。
    /// </summary>
    public async Task<object> PushViewAccessAsync(ViewAccessPushRequest req)
    {
        var siteUrl = (req.SiteUrl ?? string.Empty).Trim().TrimEnd('/');
        var source = string.IsNullOrWhiteSpace(req.Source) ? "IIS" : req.Source!.Trim().ToUpperInvariant();
        var items = req.Items ?? new List<ViewAccessItemDto>();

        var siteId = Guid.Empty;
        var site = await _db.SiteCollections.FirstOrDefaultAsync(s => s.Url == siteUrl);
        if (site?.SpId is Guid g) siteId = g;

        var prepared = new List<(ViewAccessItemDto Item, string Norm, DateTime Date, string Key)>();
        var skipped = 0;
        foreach (var it in items)
        {
            var norm = AccessUrlNormalizer.Normalize(it.DocUrl);
            var user = (it.UserLogin ?? string.Empty).Trim();
            if (norm.Length == 0 || user.Length == 0 || user == "-") { skipped++; continue; }
            // 系统/服务账号不是"人在看"，计入会让"活跃用户"榜被系统账号占满（现场实测出现 SHAREPOINT\system）。
            if (IsSystemUser(user)) { skipped++; continue; }
            var date = it.AccessDate.Date;
            prepared.Add((it, norm, date, ViewAccessKeys.GroupKey(siteId, user, norm, date)));
        }

        var keys = prepared.Select(x => x.Key).Distinct(StringComparer.Ordinal).ToList();
        var existing = keys.Count == 0
            ? new Dictionary<string, SpViewAccess>(StringComparer.Ordinal)
            : (await _db.SpViewAccesses.Where(v => keys.Contains(v.GroupKey)).ToListAsync())
                .ToDictionary(v => v.GroupKey, StringComparer.Ordinal);

        int inserted = 0, updated = 0;
        foreach (var (item, norm, date, key) in prepared)
        {
            var count = Math.Max(1, item.AccessCount);
            var user = (item.UserLogin ?? string.Empty).Trim();
            if (existing.TryGetValue(key, out var row))
            {
                // 采集侧推的是"当天累计值"，中心取较大值（与 doc_access_summary 同一套幂等语义）：
                // 失败重传 / 日志重读都不会把访问次数翻倍。
                if (count > row.AccessCount) row.AccessCount = count;
                if (item.FirstAtUtc < row.FirstAtUtc) row.FirstAtUtc = item.FirstAtUtc;
                if (item.LastAtUtc > row.LastAtUtc) row.LastAtUtc = item.LastAtUtc;
                updated++;
            }
            else
            {
                row = new SpViewAccess
                {
                    SiteId = siteId,
                    UserLogin = user.Length > 256 ? user.Substring(0, 256) : user,
                    DocLocation = norm.Length > 2000 ? norm.Substring(0, 2000) : norm,
                    AccessDate = date,
                    AccessCount = count,
                    FirstAtUtc = item.FirstAtUtc,
                    LastAtUtc = item.LastAtUtc,
                    GroupKey = key
                };
                _db.SpViewAccesses.Add(row);
                existing[key] = row;
                inserted++;
            }
        }

        await _db.SaveChangesAsync();
        return new { siteUrl, siteId, source, inserted, updated, skipped, total = prepared.Count };
    }

    /// <summary>单文档访问热度（前端展示"该文档多久没被访问/被访问过几次"）。</summary>
    public async Task<object?> GetDocumentAccessAsync(string archiveId)
    {
        var item = await _db.ArchiveItems.FirstOrDefaultAsync(i => i.ArchiveId == archiveId);
        if (item == null) return null;
        var norm = AccessUrlNormalizer.Normalize(item.OriginalUrl);
        var sum = await _db.DocAccessSummaries.FirstOrDefaultAsync(x => x.DocUrlNorm == norm);
        var trustedSince = await _db.AccessCollectorStates
            .Where(s => s.SiteUrl == (item.SiteUrl ?? string.Empty) && s.TrustedSinceUtc != null)
            .MaxAsync(s => (DateTime?)s.TrustedSinceUtc);
        return new
        {
            archiveId, docUrlNorm = norm,
            lastAccessUtc = sum?.LastAccessUtc, lastViewUtc = sum?.LastViewUtc, lastWriteUtc = sum?.LastWriteUtc,
            accessCount30d = sum?.AccessCount30d ?? 0, accessCount180d = sum?.AccessCount180d ?? 0,
            accessCount365d = sum?.AccessCount365d ?? 0, sources = sum?.Sources,
            trustedSinceUtc = trustedSince,
            dataReliable = trustedSince.HasValue
        };
    }

    private static DateTime? Max(DateTime? a, DateTime? b)
        => a == null ? b : b == null ? a : (a > b ? a : b);

    /// <summary>系统/服务账号识别（不是"人在看文档"）。</summary>
    internal static bool IsSystemUser(string? login)
    {
        if (string.IsNullOrWhiteSpace(login)) return true;
        var u = login.Trim();
        if (u.EndsWith("$", StringComparison.Ordinal)) return true;                    // 机器账号 MACHINE$
        if (u.StartsWith("NT AUTHORITY\\", StringComparison.OrdinalIgnoreCase)) return true;
        if (u.StartsWith("NT SERVICE\\", StringComparison.OrdinalIgnoreCase)) return true;
        if (u.Equals("SHAREPOINT\\system", StringComparison.OrdinalIgnoreCase)) return true;
        if (u.EndsWith("\\system", StringComparison.OrdinalIgnoreCase)) return true;
        if (u.IndexOf("apppool", StringComparison.OrdinalIgnoreCase) >= 0) return true;
        if (u.IndexOf("iis apppool", StringComparison.OrdinalIgnoreCase) >= 0) return true;
        return false;
    }

    // —— PRD v3 R8：只读在线打开（模块解析 + 打开审计）——

    /// <summary>
    /// 按 URL 解析"该路径是否已归档"（供 WFE 只读代理模块判定）。
    /// 命中返回只读元数据；未命中返回 archived=false，由 SharePoint 原管道继续处理。
    /// </summary>
    public async Task<object> ResolveOnlineOpenAsync(string? siteUrl, string? url)
    {
        var norm = AccessUrlNormalizer.Normalize(url);
        if (norm.Length == 0) return new { archived = false };
        var item = await _db.ArchiveItems
            .Where(i => i.Status == "Archived" && i.OriginalUrl != null)
            .OrderByDescending(i => i.ArchivedAt)
            .FirstOrDefaultAsync(i => i.OriginalUrl!.ToLower() == norm);
        if (item == null) return new { archived = false, docUrlNorm = norm };
        return new
        {
            archived = true, docUrlNorm = norm, archiveId = item.ArchiveId, fileName = item.FileName,
            siteUrl = item.SiteUrl, length = item.FileLength, sha256 = item.Sha256,
            readOnly = true, inline = true
        };
    }

    /// <summary>写打开/拒绝写入审计（PRD v3 R8/A20）。审计失败不影响主流程。</summary>
    public async Task WriteOpenAuditAsync(string archiveId, string? actor, string method, string result,
        string? clientIp, string? userAgent)
    {
        try
        {
            _db.ArchiveOpenAudits.Add(new ArchiveOpenAudit
            {
                ArchiveId = archiveId, Actor = actor, Method = method, Result = result,
                ClientIp = clientIp, UserAgent = userAgent, OccurredUtc = _clock.UtcNow
            });
            await _db.SaveChangesAsync();
        }
        catch { /* 审计尽力而为，不阻塞打开 */ }
    }

    public async Task<object> GetOpenAuditsAsync(string? archiveId, int take)
    {
        var query = _db.ArchiveOpenAudits.AsQueryable();
        if (!string.IsNullOrWhiteSpace(archiveId)) query = query.Where(a => a.ArchiveId == archiveId);
        var rows = await query.OrderByDescending(a => a.OccurredUtc)
            .Take(Math.Clamp(take, 1, 500)).ToListAsync();
        return new
        {
            archiveId, count = rows.Count,
            items = rows.Select(a => new
            {
                a.ArchiveId, a.Actor, a.ClientIp, a.Method, a.Result, a.UserAgent, a.OccurredUtc
            })
        };
    }

    /// <summary>
    /// PRD v3 R10-4 / A19 / A20：打开观测统计——窗口内打开成功、权限拒绝、匿名拒绝、写尝试、
    /// 未知归档、错误各多少次，外加 Top 文档与最近明细（供界面 5 秒轮询）。
    /// </summary>
    public async Task<object> GetOpenAuditStatsAsync(int windowHours, int top)
    {
        windowHours = Math.Clamp(windowHours <= 0 ? 24 : windowHours, 1, 24 * 30);
        top = Math.Clamp(top <= 0 ? 10 : top, 1, 50);
        var since = _clock.UtcNow.AddHours(-windowHours);

        var rows = await _db.ArchiveOpenAudits
            .Where(a => a.OccurredUtc >= since)
            .Select(a => new { a.ArchiveId, a.Actor, a.ClientIp, a.Method, a.Result, a.OccurredUtc })
            .ToListAsync();

        int Count(params string[] results) => rows.Count(r => results.Contains(r.Result, StringComparer.OrdinalIgnoreCase));

        var byResult = rows.GroupBy(r => r.Result)
            .Select(g => new { result = g.Key, count = g.Count() })
            .OrderByDescending(x => x.count).ThenBy(x => x.result, StringComparer.Ordinal).ToList();

        var topDocs = rows.GroupBy(r => r.ArchiveId)
            .Select(g => new
            {
                archiveId = g.Key,
                count = g.Count(),
                allowed = g.Count(x => string.Equals(x.Result, "Allowed", StringComparison.OrdinalIgnoreCase)),
                // "拒绝"只统计权限类（无权限/匿名）；写尝试单列（DeniedWrite），避免与打开被拒混淆
                denied = g.Count(x => string.Equals(x.Result, "DeniedNoPermission", StringComparison.OrdinalIgnoreCase)
                                      || string.Equals(x.Result, "DeniedAnonymous", StringComparison.OrdinalIgnoreCase)),
                writeAttempts = g.Count(x => string.Equals(x.Result, "DeniedWrite", StringComparison.OrdinalIgnoreCase)),
                lastOccurredUtc = g.Max(x => x.OccurredUtc)
            })
            .OrderByDescending(x => x.count).ThenByDescending(x => x.lastOccurredUtc)
            .Take(top).ToList();

        var recent = rows.OrderByDescending(r => r.OccurredUtc).Take(50)
            .Select(r => new { r.ArchiveId, r.Actor, r.ClientIp, r.Method, r.Result, r.OccurredUtc }).ToList();

        return new
        {
            windowHours, since, generatedAt = _clock.UtcNow,
            totalAll = await _db.ArchiveOpenAudits.CountAsync(),
            total = rows.Count,
            allowed = Count("Allowed"),
            deniedNoPermission = Count("DeniedNoPermission"),
            deniedAnonymous = Count("DeniedAnonymous"),
            writeAttempts = Count("DeniedWrite"),
            notFound = Count("NotFound"),
            errors = Count("Error"),
            byResult, topDocs, recent
        };
    }

    // —— PRD v3 R1：策略 dry-run（保存前预估命中）——

    /// <summary>
    /// 按当前条件对"最近一次扫描的候选"复算命中：文件元数据条件（大小/修改/创建/扩展名/系统路径）
    /// 已在扫描阶段应用；这里复算**访问热度条件**，并给出命中/被访问排除/数据不足三类计数与样例。
    /// </summary>
    public async Task<object?> DryRunPolicyAsync(long policyId)
    {
        var policy = await _db.ArchivePolicies.FirstOrDefaultAsync(p => p.Id == policyId);
        if (policy == null) return null;

        var items = await _db.ArchiveScanItems
            .Where(s => s.PolicyId == policyId && s.ReviewStatus == "Pending")
            .OrderByDescending(s => s.CreatedAt).Take(5000).ToListAsync();

        var accessSpec = new AccessConditionSpec
        {
            LastAccessDays = policy.LastAccessDays,
            AccessWindowDays = policy.AccessWindowDays,
            MaxAccessCountInWindow = policy.MaxAccessCountInWindow,
            NeverAccessedOnly = policy.NeverAccessedOnly
        };
        var now = _clock.UtcNow;
        DateTime? trustedSince = null;
        var accessMap = new Dictionary<string, DocAccessSummaryEntity>(StringComparer.OrdinalIgnoreCase);
        if (accessSpec.HasAny && items.Count > 0)
        {
            trustedSince = await _db.AccessCollectorStates
                .Where(s => s.SiteUrl == policy.ScopeSiteUrl && s.TrustedSinceUtc != null)
                .MaxAsync(s => (DateTime?)s.TrustedSinceUtc);
            var keys = items.Select(i => i.FullUrlNorm).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            accessMap = (await _db.DocAccessSummaries.Where(x => keys.Contains(x.DocUrlNorm)).ToListAsync())
                .ToDictionary(x => x.DocUrlNorm, StringComparer.OrdinalIgnoreCase);
        }

        int hit = 0, accessRejected = 0, accessInsufficient = 0;
        long bytes = 0;
        var samples = new List<object>();
        foreach (var it in items)
        {
            if (accessSpec.HasAny)
            {
                accessMap.TryGetValue(it.FullUrlNorm, out var row);
                var summary = row == null ? null : new DocAccessSummary
                {
                    SiteUrl = row.SiteUrl, DocUrlNorm = row.DocUrlNorm,
                    LastAccessUtc = row.LastAccessUtc, LastViewUtc = row.LastViewUtc, LastWriteUtc = row.LastWriteUtc,
                    AccessCount30d = row.AccessCount30d, AccessCount180d = row.AccessCount180d, AccessCount365d = row.AccessCount365d
                };
                var decision = AccessConditionEvaluator.Evaluate(accessSpec, summary, now, trustedSince);
                if (decision.Kind == AccessDecisionKind.InsufficientData) { accessInsufficient++; continue; }
                if (decision.Kind == AccessDecisionKind.NoMatch) { accessRejected++; continue; }
            }
            hit++;
            bytes += it.FileLength;
            if (samples.Count < 50)
                samples.Add(new { url = it.FullUrlNorm, it.LeafName, it.FileLength, it.HitReason });
        }

        return new
        {
            policyId,
            policyName = policy.Name,
            scanCandidates = items.Count,
            hit,
            accessRejected,
            accessInsufficient,
            estimatedBytes = bytes,
            estimatedGb = Math.Round(bytes / 1024.0 / 1024 / 1024, 3),
            accessConditionApplied = accessSpec.HasAny,
            accessDataTrustedSince = trustedSince,
            accessDataReliable = !accessSpec.HasAny || trustedSince.HasValue,
            note = "文件元数据条件（大小/修改时间/创建时间/扩展名/系统路径）已在扫描阶段应用；此处按当前访问数据复算访问热度条件。",
            samples
        };
    }

    // —— PRD v3 R12：到期处置（人工/审批确认后执行，不可逆）——

    /// <summary>待处置清单：到期且无法务保全（LegalHold 优先，保全期内一律不列入）。</summary>
    public async Task<object> GetDispositionPendingAsync(int take)
    {
        var now = _clock.UtcNow;
        var rows = await _db.ArchiveItems
            .Where(i => i.Status == "Expired" && i.ExpireAt != null && i.ExpireAt <= now
                        && (i.LegalHoldUntil == null || i.LegalHoldUntil <= now))
            .OrderBy(i => i.ExpireAt)
            .Take(Math.Clamp(take, 1, 500)).ToListAsync();
        var held = await _db.ArchiveItems
            .CountAsync(i => i.Status == "Expired" && i.LegalHoldUntil != null && i.LegalHoldUntil > now);
        return new
        {
            generatedAt = now,
            pending = rows.Count,
            heldByLegalHold = held,
            confirmPhrase = "DELETE",
            items = rows.Select(i => new
            {
                i.ArchiveId, i.SiteUrl, i.OriginalUrl, i.FileName, i.FileLength,
                i.ExpireAt, i.ShortcutUrl, i.IsDeduplicated, i.Sha256
            })
        };
    }

    /// <summary>
    /// 执行到期处置（PRD v3 R12）：必须 confirm="DELETE"；法务保全优先；去重主副本仍被引用则延后；
    /// 成功删除归档内容 + 占位，状态置 Disposed，全程写审计。
    /// </summary>
    public async Task<(string Kind, object? Payload)> ExecuteDispositionAsync(DispositionRequest req, string actor)
    {
        if (!string.Equals(req.Confirm, "DELETE", StringComparison.OrdinalIgnoreCase)) return ("ConfirmRequired", null);
        var ids = (req.ArchiveIds ?? new List<string>())
            .Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).Distinct().ToList();
        if (ids.Count == 0) return ("NoTargets", null);

        var now = _clock.UtcNow;
        int disposed = 0, held = 0, missing = 0, failed = 0, deferred = 0;
        var details = new List<object>();
        foreach (var id in ids)
        {
            var item = await _db.ArchiveItems.FirstOrDefaultAsync(i => i.ArchiveId == id);
            if (item == null) { missing++; details.Add(new { archiveId = id, result = "NotFound" }); continue; }
            if (item.LegalHoldUntil.HasValue && item.LegalHoldUntil > now)
            { held++; details.Add(new { archiveId = id, result = "HeldByLegalHold", until = item.LegalHoldUntil }); continue; }

            ArchiveContentRef? refRow = null;
            if (!string.IsNullOrWhiteSpace(item.Sha256))
                refRow = await _db.ArchiveContentRefs.FindAsync(new object?[] { item.Sha256! });
            if (!item.IsDeduplicated && refRow != null && refRow.RefCount > 1)
            { deferred++; details.Add(new { archiveId = id, result = "DeferredSharedContent", refCount = refRow.RefCount }); continue; }

            try
            {
                await _storage.DeleteAsync(id);
                if (!string.IsNullOrEmpty(item.ShortcutUrl))
                {
                    // 现场缺陷（2026-09-22 到期处置演练）：中心进程里的 ISharePointGateway 在部署形态下是
                    // **本地模拟网关**（LocalFileSharePointGateway），它删不到真实 SharePoint 里的占位文件 ——
                    // 实测处置后归档内容已删、但 SP 里的占位仍返回 200（493 字节），用户点开就是残留占位。
                    // 正确做法：占位删除交给**农场上的归档 Agent**做起（它才有 SOM），
                    // 这里入队一个 RemovePlaceholder 任务（复用 RestoreRequested 的可领取状态）。
                    _db.ArchiveJobs.Add(new ArchiveJob
                    {
                        JobType = "RemovePlaceholder", ArchiveId = id, Status = "RestoreRequested",
                        SiteUrl = item.SiteUrl, RequestedBy = actor, RequestedAt = now
                    });
                    _db.ArchiveEvents.Add(Event(id, null, "PlaceholderCleanupQueued", actor, "API",
                        "已入队清理 SharePoint 占位（由农场归档 Agent 执行）"));
                }
                if (refRow != null && --refRow.RefCount <= 0) _db.ArchiveContentRefs.Remove(refRow);
                item.Status = "Disposed";
                _db.ArchiveEvents.Add(Event(id, null, "Disposed", actor, "API", "到期处置执行：已删除归档与占位（显式确认 DELETE）"));
                disposed++;
                details.Add(new { archiveId = id, result = "Disposed" });
            }
            catch (Exception ex)
            {
                failed++;
                details.Add(new { archiveId = id, result = "Failed", error = ex.Message });
            }
        }
        await _db.SaveChangesAsync();
        await _audit.WriteAsync(actor, "DispositionExecute", "ArchiveItem",
            string.Join(",", ids.Take(20)), detail: $"disposed={disposed} held={held} deferred={deferred} failed={failed}");
        return ("Ok", new { disposed, held, deferred, missing, failed, details });
    }

    /// <summary>
    /// PRD v3 R1：可选文件夹清单（来自最近扫描结果），供策略"文件夹范围"选择器使用。
    /// 返回每个文件夹及其**含子目录**的文件数，避免用户手写路径写错。
    /// </summary>
    public async Task<object> GetPolicyFoldersAsync(string? siteUrl)
    {
        var site = (siteUrl ?? string.Empty).Trim();
        var query = _db.ArchiveScanItems.Where(s => s.DirName != null);
        if (site.Length > 0) query = query.Where(s => s.SiteUrl == site);
        var grouped = await query
            .GroupBy(s => s.DirName!)
            .Select(g => new { Dir = g.Key, Count = g.Count() })
            .Take(5000).ToListAsync();

        // 把每个目录的文件数向上累加到所有祖先目录（父目录显示"含子目录"总数）
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var g in grouped)
        {
            var path = "/" + g.Dir.Replace('\\', '/').Trim('/');
            var current = path;
            var guard = 0;
            while (current.Length > 1 && guard++ < 64)
            {
                counts[current] = counts.TryGetValue(current, out var c) ? c + g.Count : g.Count;
                var slash = current.LastIndexOf('/');
                if (slash <= 0) break;
                current = current.Substring(0, slash);
            }
        }

        return new
        {
            siteUrl = site,
            scannedFolders = grouped.Count,
            // 扁平清单（兼容旧前端/接口）
            folders = counts.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .Select(kv => new { path = kv.Key, fileCount = kv.Value }).ToList(),
            // 树形结构（现场反馈：扁平表太简陋，管理界面要能按树选文件夹）
            tree = BuildFolderTree(counts)
        };
    }

    /// <summary>
    /// 把"路径 → 含子目录文件数"的扁平字典建成树（PRD v3 R1）。
    /// 注意：扫描结果的 DirName 可能只覆盖站点的一部分（未扫描到的文件夹不会出现），
    /// 因此界面同时提示"来自最近扫描结果"，并允许手动微调路径。
    /// </summary>
    private static List<object> BuildFolderTree(Dictionary<string, int> counts)
    {
        if (counts.Count == 0) return new List<object>();
        var nodes = new Dictionary<string, FolderNode>(StringComparer.OrdinalIgnoreCase);
        FolderNode Node(string path)
        {
            if (!nodes.TryGetValue(path, out var n))
                nodes[path] = n = new FolderNode
                {
                    Path = path,
                    Name = path.Length <= 1 ? path : path.Substring(path.LastIndexOf('/') + 1),
                    FileCount = counts.TryGetValue(path, out var c) ? c : 0
                };
            return n;
        }
        foreach (var kv in counts)
        {
            var node = Node(kv.Key);
            var parentPath = ParentOf(kv.Key);
            while (!string.IsNullOrEmpty(parentPath) && parentPath!.Length > 1)
            {
                var parent = Node(parentPath!);
                if (!parent.Children.Contains(node)) parent.Children.Add(node);
                node = parent;
                parentPath = ParentOf(parentPath!);
            }
        }
        var roots = nodes.Values.Where(n => { var p = ParentOf(n.Path); return string.IsNullOrEmpty(p) || p!.Length <= 1; })
            .OrderBy(n => n.Path, StringComparer.OrdinalIgnoreCase).ToList();
        return roots.Select(ToDto).ToList();

        static string? ParentOf(string path)
        {
            var p = path.TrimEnd('/');
            var i = p.LastIndexOf('/');
            return i <= 0 ? null : p.Substring(0, i);
        }
        static object ToDto(FolderNode n) => new
        {
            path = n.Path, name = n.Name, fileCount = n.FileCount,
            children = n.Children.OrderBy(c => c.Path, StringComparer.OrdinalIgnoreCase).Select(ToDto).ToList()
        };
    }

    private sealed class FolderNode
    {
        public string Path { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public int FileCount { get; set; }
        public List<FolderNode> Children { get; } = new();
    }

    /// <summary>
    /// PRD v3 R8 降级链：按需水合（打开归档文档时改走"先还原再打开"）。
    /// 幂等：已有未完成还原任务则直接返回其 jobId，不重复建任务。
    /// </summary>
    public async Task<(string Kind, object? Payload)> RequestRecallAsync(RecallRequest req, string actor)
    {
        var item = await _db.ArchiveItems.FirstOrDefaultAsync(i => i.ArchiveId == req.ArchiveId);
        if (item == null) return ("NotFound", null);

        if (string.Equals(item.Status, "RestoreRequested", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(item.Status, "Restoring", StringComparison.OrdinalIgnoreCase))
        {
            var running = await FindActiveJobAsync(item.ArchiveId, "Restore");
            return ("Ok", new { recalled = true, alreadyRequested = true, jobId = running?.Id, status = item.Status });
        }

        if (!string.Equals(item.Status, "Archived", StringComparison.OrdinalIgnoreCase))
            return ("Ok", new { recalled = false, status = item.Status, message = "该项当前不可按需水合（非 Archived 状态）" });

        var now = _clock.UtcNow;
        var job = new ArchiveJob
        {
            JobType = "Restore", ArchiveId = item.ArchiveId, Status = "RestoreRequested",
            SiteUrl = item.SiteUrl, Priority = 0, RequestedBy = actor, RequestedAt = now, MaxRetry = 3,
            // 现场事故（2026-09-19）：按需水合没把冲突模式带给 Agent → Agent 默认 Rename，
            // 结果真实内容被写成 "xxx.restored-<时间>.bin"，原地占位仍在（用户以为没还原）。
            // 水合的目标就是"回到原位置"，因此这里默认 Overwrite，并尊重调用方显式传入的模式。
            TargetOverridePath = string.IsNullOrWhiteSpace(req.ConflictMode) ? "Overwrite" : req.ConflictMode
        };
        _db.ArchiveJobs.Add(job);
        item.Status = "RestoreRequested";
        _db.ArchiveEvents.Add(Event(item.ArchiveId, null, "RecallRequested", actor, "API",
            "只读代理降级：按需水合（冲突模式=" + (req.ConflictMode ?? "Rename") + "）"));
        await _db.SaveChangesAsync();
        await _audit.WriteAsync(actor, "OnlineOpenRecall", "ArchiveItem", item.ArchiveId, null);
        return ("Ok", new { recalled = true, alreadyRequested = false, jobId = job.Id, status = item.Status });
    }

    private static string MergeSources(string? existing, string source)
    {
        if (string.IsNullOrWhiteSpace(existing)) return source;
        return existing!.IndexOf(source, StringComparison.OrdinalIgnoreCase) >= 0 ? existing : existing + "," + source;
    }

    /// <summary>PRD V1.1 R6：归档任务监控聚合（前端 5s 轮询数据源）。
    /// 每 ARCHIVE Agent：心跳 + site 绑定 + worker 明细（Stale 判定：租约过期且状态 Running/Claiming → 心跳中断）；
    /// 按网站集任务摘要；扫描状态（archive_scan_state）。</summary>
    public async Task<object> GetAgentMonitorAsync(int? staleMinutes = null)
    {
        var now = _clock.UtcNow;
        // 现场反馈（2026-09-19）：历史上跑过测试/演练的 Agent 行会一直留在 ServerNodes 里，
        // 监控页越长越乱（"心跳中断 + 已完成 1390 / 失败 9" 混在一起，看不出哪些是当前在线的）。
        // 这里给每个 Agent 补 alive / heartbeatAgeSeconds，默认阈值 5 分钟（心跳间隔 5s），
        // 由前端做"全部 / 在线 / 离线"过滤；清理走 ArchiveAgentsPruneAsync（拒绝删除仍持有 Running 租约的 Agent）。
        var staleAfter = Math.Max(1, staleMinutes ?? 5);
        var nodes = await _db.ServerNodes.Where(n => n.ServerRole == "ARCHIVE").ToListAsync();
        var workers = await _db.ArchiveAgentWorkers.ToListAsync();
        var agentSites = await _db.ArchiveAgentSites.ToListAsync();
        var scans = await _db.ArchiveScanStates.ToListAsync();
        // PRD v3 R4/R5：FastScan 候选复核状态分布（前端扫描观测）
        var scanItems = await _db.ArchiveScanItems
            .GroupBy(x => x.ReviewStatus)
            .Select(g => new { status = g.Key, count = g.Count() })
            .ToListAsync();

        // worker.currentJobId → job → item.FileLength（前端进度条 = processedBytes / fileLength，PRD V1.1 R5）
        var activeJobIds = workers.Where(w => w.CurrentJobId.HasValue).Select(w => w.CurrentJobId!.Value).Distinct().ToList();
        var jobFileLength = new Dictionary<long, long>();
        if (activeJobIds.Count > 0)
        {
            var jobs = await _db.ArchiveJobs.Where(j => activeJobIds.Contains(j.Id))
                .Select(j => new { j.Id, j.ArchiveId }).ToListAsync();
            var archiveIds = jobs.Where(j => j.ArchiveId != null).Select(j => j.ArchiveId!).Distinct().ToList();
            var lenMap = archiveIds.Count > 0
                ? await _db.ArchiveItems.Where(i => archiveIds.Contains(i.ArchiveId))
                    .ToDictionaryAsync(i => i.ArchiveId, i => i.FileLength)
                : new Dictionary<string, long>();
            foreach (var j in jobs)
                if (j.ArchiveId != null && lenMap.TryGetValue(j.ArchiveId, out var len)) jobFileLength[j.Id] = len;
        }
        var jobSummary = await _db.ArchiveJobs
            .GroupBy(j => j.SiteUrl ?? string.Empty)
            .Select(g => new
            {
                site = g.Key,
                total = g.Count(),
                pending = g.Count(x => x.Status == "ArchivePending" || x.Status == "RestoreRequested"),
                running = g.Count(x => x.Status == "Running"),
                completed = g.Count(x => x.Status == "Completed"),
                failed = g.Count(x => x.Status == "Failed")
            })
            .ToListAsync();

        return new
        {
            generatedAt = now,
            staleAfterMinutes = staleAfter,
            agents = nodes.Select(n => new
            {
                agentId = n.AgentId,
                siteUrl = n.SiteUrl,
                machineName = n.MachineName,
                // PRD v3 R6：一机一 Agent 可绑定多网站集，前端按"服务器 → 网站集 → 槽位"展示
                sites = agentSites.Where(s => s.AgentId == n.AgentId).Select(s => s.SiteUrl).OrderBy(s => s).ToList(),
                status = n.Status,
                lastHeartbeat = n.LastHeartbeat,
                // 在线判定用"心跳新鲜度"而不是 status 字段：Agent 被杀时状态会停在 Running/Idle，
                // 只有心跳时间才说明它此刻到底在不在。
                heartbeatAgeSeconds = n.LastHeartbeat.HasValue ? (long?)(now - n.LastHeartbeat.Value).TotalSeconds : null,
                alive = n.LastHeartbeat.HasValue && (now - n.LastHeartbeat.Value).TotalMinutes <= staleAfter,
                version = n.AgentVersion,
                workers = workers.Where(w => w.AgentId == n.AgentId).Select(w => new
                {
                    slot = w.WorkerSlot,
                    status = w.LeaseExpiresAt.HasValue && w.LeaseExpiresAt < now
                        ? "Stale"   // 心跳中断：租约过期即判（不限状态——Idle 槽位心跳停止同样中断，前端据此显示"心跳中断"）
                        : w.Status,
                    currentJobId = w.CurrentJobId,
                    fileLength = w.CurrentJobId.HasValue && jobFileLength.TryGetValue(w.CurrentJobId.Value, out var len) ? len : (long?)null,
                    processedBytes = w.ProcessedBytes,
                    bytesPerSecond = w.BytesPerSecond,
                    successCount = w.SuccessCount,
                    failureCount = w.FailureCount,
                    lastError = w.LastError,
                    heartbeatAt = w.HeartbeatAt,
                    leaseExpiresAt = w.LeaseExpiresAt
                }).OrderBy(w => w.slot).ToList()
            }),
            sites = jobSummary,
            scans = scans.Select(s => new
            {
                policyId = s.PolicyId,
                siteUrl = s.SiteUrl,
                scanStatus = s.ScanStatus,
                watermarkUtc = s.WatermarkUtc,
                itemsScannedTotal = s.ItemsScannedTotal,
                itemsQueuedTotal = s.ItemsQueuedTotal,
                lastScanStartedUtc = s.LastScanStartedUtc,
                lastScanCompletedUtc = s.LastScanCompletedUtc,
                lastError = s.LastError
            }),
            scanItems
        };
    }

    // —— 目录树（管理中心"选择归档目录"，2026-09-19 新增）——

    /// <summary>
    /// 扫描进度与历史（现场口径："可以查看扫描进度和历史"）：
    /// 按 FastScan 的 run（每台 Agent 每轮一个 run_id）汇总——候选数、复核通过/拒绝、已入队、
    /// 以及本轮覆盖的站点。页面展示最近 N 轮，配合"扫描进度（按站点）"看当前进度。
    /// </summary>
    public async Task<object> GetScanRunsAsync(int take = 20)
    {
        take = Math.Clamp(take, 1, 200);
        var rows = await _db.ArchiveScanItems
            .GroupBy(x => new { x.RunId, x.PolicyId, x.SiteUrl })
            .Select(g => new
            {
                runId = g.Key.RunId,
                policyId = g.Key.PolicyId,
                siteUrl = g.Key.SiteUrl,
                candidates = g.Count(),
                verified = g.Count(x => x.ReviewStatus == "Verified" || x.ReviewStatus == "Queued"),
                rejected = g.Count(x => x.ReviewStatus == "Rejected"),
                queued = g.Count(x => x.ReviewStatus == "Queued"),
                pending = g.Count(x => x.ReviewStatus == "Pending"),
                startedAt = g.Min(x => x.CreatedAt),
                finishedAt = g.Max(x => x.CreatedAt)
            })
            .OrderByDescending(x => x.finishedAt)
            .Take(take)
            .ToListAsync();

        var policyIds = rows.Select(r => r.policyId).Distinct().ToList();
        var names = await _db.ArchivePolicies.Where(p => policyIds.Contains(p.Id))
            .Select(p => new { p.Id, p.Name }).ToDictionaryAsync(p => p.Id, p => p.Name);

        return new
        {
            generatedAt = _clock.UtcNow,
            total = rows.Count,
            runs = rows.Select(r => new
            {
                runId = r.runId.ToString(),
                policyId = r.policyId,
                policyName = names.TryGetValue(r.policyId, out var n) ? n : ("#" + r.policyId),
                siteUrl = r.siteUrl,
                candidates = r.candidates,
                verified = r.verified,
                rejected = r.rejected,
                queued = r.queued,
                pending = r.pending,
                startedAt = r.startedAt,
                finishedAt = r.finishedAt,
                seconds = (int)Math.Max(0, (r.finishedAt - r.startedAt).TotalSeconds)
            })
        };
    }

    /// <summary>
    /// Agent 上报一个网站集的目录树（整片覆盖式 upsert：先删该站点旧行，再插新行）。
    ///
    /// 为什么由 Agent 上报：中心服务没有农场 SQL 直读权限（最小权限原则，只连监控库），
    /// 只有 Agent（archive_ro）能读配置库 SiteMap + 内容库 AllDocs/Lists。
    /// </summary>
    public async Task<object> PushSiteTreeAsync(SiteTreePushRequest req)
    {
        var now = _clock.UtcNow;
        var siteUrl = (req.SiteUrl ?? string.Empty).Trim();
        if (siteUrl.Length == 0) return new { siteUrl, folders = 0, removed = 0 };
        var sitePath = NormalizeTreePath(req.SitePath);

        var old = await _db.ArchiveSiteTreeNodes.Where(x => x.SiteUrl == siteUrl).ToListAsync();
        if (old.Count > 0) _db.ArchiveSiteTreeNodes.RemoveRange(old);

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var added = 0;
        // 站点自身也落一行（path == sitePath）：空网站集/没目录的站点也要能在树里出现并被选中
        if (sitePath.Length > 1)
        {
            _db.ArchiveSiteTreeNodes.Add(new ArchiveSiteTreeNode
            {
                AgentId = req.AgentId, SiteUrl = siteUrl, SitePath = sitePath,
                Path = sitePath, ParentPath = null, Name = LastSegment(sitePath), Depth = 0,
                FileCount = 0, UpdatedAt = now
            });
            seen.Add(sitePath);
        }
        foreach (var f in req.Folders ?? new List<SiteTreeFolderDto>())
        {
            var path = NormalizeTreePath(f.Path);
            if (path.Length == 0 || !seen.Add(path)) continue;
            var name = string.IsNullOrWhiteSpace(f.Name) ? LastSegment(path) : f.Name!.Trim();
            if (name.Length == 0) continue;
            _db.ArchiveSiteTreeNodes.Add(new ArchiveSiteTreeNode
            {
                AgentId = req.AgentId, SiteUrl = siteUrl, SitePath = sitePath,
                Path = path, ParentPath = ParentOf(path, sitePath), Name = name,
                Depth = DepthOf(path, sitePath), FileCount = Math.Max(0, f.FileCount), UpdatedAt = now
            });
            added++;
        }
        await _db.SaveChangesAsync();
        return new { siteUrl, folders = added, removed = old.Count };
    }

    /// <summary>
    /// 管理中心目录树：网站集（可选按关键字过滤）→ 嵌套目录。
    /// 返回结构刻意"轻"：站点 + 目录路径 + 名称（页面不展示文件数等噪声信息）。
    /// </summary>
    public async Task<object> GetSiteTreeAsync(string? siteUrl = null, string? keyword = null)
    {
        var q = _db.ArchiveSiteTreeNodes.AsQueryable();
        if (!string.IsNullOrWhiteSpace(siteUrl))
        {
            var s = siteUrl.Trim().TrimEnd('/');
            q = q.Where(x => x.SiteUrl == s || x.SiteUrl == s + "/");
        }
        if (!string.IsNullOrWhiteSpace(keyword))
        {
            var k = keyword.Trim();
            q = q.Where(x => x.Path.Contains(k) || x.SiteUrl.Contains(k));
        }
        var rows = await q.OrderBy(x => x.SiteUrl).ThenBy(x => x.Path).Take(20000).ToListAsync();
        var updatedAt = rows.Count > 0 ? rows.Max(r => r.UpdatedAt) : (DateTime?)null;

        var sites = rows.GroupBy(r => r.SiteUrl).Select(g =>
        {
            // 站点自身那行（path == sitePath）只用来表示"这个网站集存在"；不放进 children，避免重复节点
            var all = g.ToList();
            var siteRoot = all.FirstOrDefault(x => string.Equals(x.Path, x.SitePath, StringComparison.OrdinalIgnoreCase));
            var list = all.Where(x => !string.Equals(x.Path, x.SitePath, StringComparison.OrdinalIgnoreCase))
                          .OrderBy(x => x.Path).ToList();
            var byPath = list.ToDictionary(x => x.Path, StringComparer.OrdinalIgnoreCase);
            var children = new Dictionary<string, List<object>>(StringComparer.OrdinalIgnoreCase);
            var roots = new List<object>();
            foreach (var node in list)
            {
                var childList = new List<object>();
                children[node.Path] = childList;
                var self = (object)new { path = node.Path, name = node.Name, children = childList };
                var parent = node.ParentPath;
                if (parent != null && byPath.ContainsKey(parent) && children.TryGetValue(parent, out var plist)) plist.Add(self);
                else roots.Add(self);
            }
            return new
            {
                siteUrl = g.Key,
                sitePath = siteRoot?.SitePath ?? list.FirstOrDefault()?.SitePath,
                name = siteRoot?.Name ?? (list.FirstOrDefault()?.SitePath ?? g.Key),
                folderCount = list.Count,
                folders = roots
            };
        }).ToList();

        return new { generatedAt = _clock.UtcNow, updatedAt, siteCount = sites.Count,
            sites, hint = "目录树由 Agent 采集（配置库全部网站集 + 内容库目录）；刚建目录/新站点如未出现，等下一轮采集或手动触发一次。" };
    }

    private static string NormalizeTreePath(string? raw)
    {
        var p = (raw ?? string.Empty).Trim().Replace('\\', '/');
        if (p.Length == 0) return string.Empty;
        if (!p.StartsWith("/", StringComparison.Ordinal)) p = "/" + p;
        while (p.Contains("//")) p = p.Replace("//", "/");
        return p.Length > 1 ? p.TrimEnd('/') : p;
    }

    private static string LastSegment(string path)
    {
        var i = path.LastIndexOf('/');
        return i >= 0 && i < path.Length - 1 ? path.Substring(i + 1) : path;
    }

    private static int DepthOf(string path, string? sitePath)
    {
        var site = NormalizeTreePath(sitePath);
        var rel = path.StartsWith(site, StringComparison.OrdinalIgnoreCase) ? path.Substring(site.Length) : path;
        return rel.Split('/', StringSplitOptions.RemoveEmptyEntries).Length;
    }

    private static string? ParentOf(string path, string? sitePath)
    {
        var site = NormalizeTreePath(sitePath);
        var i = path.LastIndexOf('/');
        if (i <= 0) return null;
        var parent = path.Substring(0, i);
        return parent.Length == 0 || parent.Length < site.Length ? null : parent;
    }

    /// <summary>
    /// 清理"离线 Agent"登记行（ServerNodes + 槽位 + 网站集绑定）。
    ///
    /// 现场背景（2026-09-19 大站点演练）：历史演练/测试留下的 Agent 会永久留在 registry 里，
    /// 监控页被"心跳中断 + 已完成 1390 / 失败 9"的历史行淹没，运维无法一眼看出当前到底谁在线。
    /// 护栏：① 只删 ARCHIVE 角色；② 只删心跳早于阈值的；③ **任何仍持有 Running 任务租约的 Agent 一律不删**
    /// （删了会让在跑的任务失去归属）；④ 全程写审计，返回逐条原因。
    /// </summary>
    public async Task<object> PruneAgentsAsync(int olderThanMinutes, string actor)
    {
        var cutoff = _clock.UtcNow.AddMinutes(-Math.Max(1, olderThanMinutes));
        var nodes = await _db.ServerNodes.Where(n => n.ServerRole == "ARCHIVE").ToListAsync();
        var runningOwners = (await _db.ArchiveJobs
                .Where(j => j.Status == "Running" && j.LeaseOwner != null)
                .Select(j => j.LeaseOwner!).Distinct().ToListAsync())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var removed = new List<object>();
        var kept = new List<object>();
        foreach (var n in nodes)
        {
            if (n.LastHeartbeat.HasValue && n.LastHeartbeat.Value >= cutoff)
            {
                kept.Add(new { agentId = n.AgentId, reason = "心跳仍新鲜", lastHeartbeat = n.LastHeartbeat }); continue;
            }
            if (runningOwners.Contains(n.AgentId ?? string.Empty))
            {
                kept.Add(new { agentId = n.AgentId, reason = "仍持有 Running 任务租约", lastHeartbeat = n.LastHeartbeat }); continue;
            }
            _db.ArchiveAgentWorkers.RemoveRange(await _db.ArchiveAgentWorkers.Where(w => w.AgentId == n.AgentId).ToListAsync());
            _db.ArchiveAgentSites.RemoveRange(await _db.ArchiveAgentSites.Where(s => s.AgentId == n.AgentId).ToListAsync());
            _db.ServerNodes.Remove(n);
            removed.Add(new { agentId = n.AgentId, machineName = n.MachineName, lastHeartbeat = n.LastHeartbeat });
        }
        await _db.SaveChangesAsync();
        if (removed.Count > 0)
            await _audit.WriteAsync(actor, "PruneArchiveAgents", "ServerNode", "ARCHIVE",
                $"清理离线 Agent {removed.Count} 个（阈值 {olderThanMinutes} 分钟）");
        return new { cutoff, olderThanMinutes, removedCount = removed.Count, removed, keptCount = kept.Count, kept };
    }

    public async Task ArchiveAgentHeartbeatAsync(ArchiveHeartbeatRequest req)
    {
        var now = _clock.UtcNow;
        var node = await _db.ServerNodes.FirstOrDefaultAsync(s => s.AgentId == req.AgentId);
        if (node == null)
        {
            node = new ServerNode { EnvironmentId = (await _db.Environments.FirstAsync()).Id, ServerName = req.AgentId, ServerRole = "ARCHIVE", AgentId = req.AgentId };
            _db.ServerNodes.Add(node);
        }
        node.AgentVersion = req.Version;
        // PRD v3 R6：物理服务器名与角色（AgentId 可能带后缀，机器名单独登记）
        if (!string.IsNullOrWhiteSpace(req.MachineName)) node.MachineName = req.MachineName;
        if (!string.IsNullOrWhiteSpace(req.AgentRole)) node.AgentRole = req.AgentRole;
        node.Status = req.Status ?? "Online";
        node.LastHeartbeat = now;
        // PRD v3 R6：登记网站集绑定集合（一机一 Agent 可绑多站点），claim 按 archive_agent_site 过滤。
        // 只有显式声明 SiteUrls[] 才写集合（这是权威声明）；旧版单值 SiteUrl 保持"首次登记后不可覆盖"，
        // 避免配错的旧版 Agent 用错误站点覆盖登记值、绕过 ConfigMismatch 防护。
        var requestedSites = (req.SiteUrls ?? new List<string>())
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (requestedSites.Count > 0)
        {
            var registered = await _db.ArchiveAgentSites.Where(s => s.AgentId == req.AgentId).ToListAsync();
            foreach (var site in requestedSites)
            {
                var row = registered.FirstOrDefault(x => string.Equals(x.SiteUrl, site, StringComparison.OrdinalIgnoreCase));
                if (row == null)
                {
                    row = new ArchiveAgentSite { AgentId = req.AgentId, SiteUrl = site };
                    _db.ArchiveAgentSites.Add(row);
                    registered.Add(row);
                }
                row.MachineName = req.MachineName ?? node.MachineName;
                row.UpdatedAt = now;
            }

            // 现场实测（2026-09-22）：登记集合只增不删，写错一次就永久留着（把
            // "http://a,http://b" 当成一个网站集登记进去了，界面显示"站点数=2"但两个都不是真的）。
            // 更严重的是把网站集改走之后，旧站点仍在集合里，Agent 会继续领到它已不负责的
            // 站点任务（claim 按 archive_agent_site 过滤），任务无限失败重试。
            // 心跳里的 SiteUrls 是权威声明，因此这里把"未再声明"的行删除。
            // 注意：只在本次声明非空时做清理——空声明（配置读失败等）按"不改动"处理。
            var stale = registered
                .Where(r => r.Id != 0 && !requestedSites.Contains(r.SiteUrl, StringComparer.OrdinalIgnoreCase))
                .ToList();
            if (stale.Count > 0)
            {
                _db.ArchiveAgentSites.RemoveRange(stale);
                await _audit.WriteAsync(req.AgentId, "ArchiveAgentSiteRebind", "ArchiveAgent",
                    req.AgentId,
                    $"声明 {requestedSites.Count} 个网站集；移除 {stale.Count} 个不再负责：{string.Join(", ", stale.Select(s => s.SiteUrl))}");
            }
        }
        else if (!string.IsNullOrWhiteSpace(req.SiteUrl) && node.SiteUrl == null)
        {
            // PRD V1.1 R1：旧版单站点绑定，仅首次登记（SiteUrl 为空）时写入，之后不可覆盖
            node.SiteUrl = req.SiteUrl;
        }

        // PRD V1.1 R4：worker 级心跳 upsert（agent_id + worker_slot 唯一键），租约 = now + WorkerLeaseSeconds（默认 60）
        var lease = TimeSpan.FromSeconds(req.WorkerLeaseSeconds ?? 60);
        if (req.Workers is { Count: > 0 })
        {
            foreach (var w in req.Workers)
            {
                var row = await _db.ArchiveAgentWorkers.FirstOrDefaultAsync(x => x.AgentId == req.AgentId && x.WorkerSlot == w.Slot);
                if (row == null)
                {
                    row = new ArchiveAgentWorker { AgentId = req.AgentId, WorkerSlot = w.Slot };
                    _db.ArchiveAgentWorkers.Add(row);
                }
                if (!string.IsNullOrWhiteSpace(req.SiteUrl)) row.SiteUrl = req.SiteUrl;
                if (!string.IsNullOrWhiteSpace(req.MachineName)) row.MachineName = req.MachineName;
                if (!string.IsNullOrWhiteSpace(req.Version)) row.AgentVersion = req.Version;
                row.Status = string.IsNullOrWhiteSpace(w.Status) ? "Idle" : w.Status;
                row.CurrentJobId = w.CurrentJobId;
                if (w.ProcessedBytes.HasValue) row.ProcessedBytes = w.ProcessedBytes.Value;
                if (w.BytesPerSecond.HasValue) row.BytesPerSecond = w.BytesPerSecond.Value;
                if (w.SuccessCount.HasValue) row.SuccessCount = w.SuccessCount.Value;
                if (w.FailureCount.HasValue) row.FailureCount = w.FailureCount.Value;
                // 现场缺陷（2026-09-23 第二农场）：这里原来是 `if (!IsNullOrWhiteSpace(w.LastError)) …`，
                // 于是"只写非空、永不清理"——agent 在 15:13 那次中心不可达后恢复并正常归档了 12 个任务,
                // 中心界面上仍然一直挂着"发送请求时出错。"（人工看会以为这台 agent 坏了）。
                // 语义改成**镜像 agent 的当前状态**：agent 侧清零（下一次成功轮询）→ 中心同步清零；
                // 历史失败次数仍由 failure_count 累计，不丢诊断信息。
                row.LastError = w.LastError;
                row.HeartbeatAt = now;
                row.LeaseExpiresAt = now.Add(lease);
                row.StartedAt ??= now;
            }
        }
        await _db.SaveChangesAsync();
    }

    public async Task<(string Kind, object? Payload)> ClaimJobAsync(ClaimRequest req)
    {
        var now = _clock.UtcNow;
        var lease = TimeSpan.FromSeconds(req.LeaseSeconds ?? 300);

        // PRD V1.1 R2 + v3 R6：带 site 信息的 Agent 必须先心跳登记且与登记值一致（防配置漂移）。
        // 优先用已登记网站集集合（archive_agent_site，支持一机一 Agent 绑多站点）；集合为空时回退单值 server_node.site_url（旧版协议）。
        var registeredSites = await _db.ArchiveAgentSites
            .Where(s => s.AgentId == req.AgentId).Select(s => s.SiteUrl).ToListAsync();
        var useSiteSet = registeredSites.Count > 0;
        if (!string.IsNullOrWhiteSpace(req.SiteUrl))
        {
            var node = await _db.ServerNodes.FirstOrDefaultAsync(s => s.AgentId == req.AgentId);
            if (node == null) return ("ConfigMismatch", null);
            var siteOk = useSiteSet
                ? registeredSites.Any(s => string.Equals(s, req.SiteUrl, StringComparison.OrdinalIgnoreCase))
                : string.Equals(node.SiteUrl, req.SiteUrl, StringComparison.OrdinalIgnoreCase);
            if (!siteOk) return ("ConfigMismatch", null);
        }

        // 存储位置是【单一真相源】：取配置页（archive_storage_setting，DB 覆盖 ?? appsettings），随 claim 下发给 Agent。
        // Agent 不再自带 StorageRoot——它写哪里完全由中心配置页决定，避免"中心一套、Agent 一套"漂移。
        var eff = _settings != null ? await _settings.GetEffectiveAsync() : null;
        var cfgRoot = _config?["Archive:StorageRoot"];
        var storageRoot = eff?.StorageRoot ?? (string.IsNullOrWhiteSpace(cfgRoot) ? null : cfgRoot);
        var storageBackend = eff?.Backend ?? _config?["Archive:Backend"] ?? "Local";
        // PRD v3 R7：Agent 侧据此决定是否加密写入（中心启用加密而 Agent 无密钥时，Agent 必须失败而不是明文落盘）
        var encryptionEnabled = eff?.Encrypted ?? !string.IsNullOrWhiteSpace(_config?["Archive:EncryptionKey"]);
        var restoreUrlBase = await ResolveRestoreUrlBaseAsync();
        var shortcutMode = ResolveShortcutMode();
        var placeholderMode = _config?["Archive:PlaceholderMode"];
        if (string.IsNullOrWhiteSpace(placeholderMode)) placeholderMode = "ReadOnlyProxy";
        var openUrlBase = await ResolveOpenUrlBaseAsync();

        // PRD V1.1 R9：原子领取——单条 UPDATE TOP(1) WITH (UPDLOCK, READPAST) + OUTPUT。
        // SQL Server 行锁串行化 + WHERE 条件在锁后重新评估，任何并发下同一任务至多被一个 worker 领取，
        // 不再依赖 EF 乐观并发循环（高并发实测 EF 循环会重复领取）。旧 Agent（无 siteUrl）走全局池分支。
        var claimed = useSiteSet
            ? await ClaimAtomicallyForAgentSitesAsync(req.AgentId, lease)
            : (req.SiteUrl is { Length: > 0 }
                ? await ClaimAtomicallyAsync(req.AgentId, lease, req.SiteUrl)
                : await ClaimAtomicallyAsync(req.AgentId, lease, null));
        if (claimed == null) return ("None", null);

        // 领取成功后同步 item 状态（单 worker 独占，无并发风险）
        var job = await _db.ArchiveJobs.FirstAsync(j => j.Id == claimed.Id);
        var item = await _db.ArchiveItems.FirstOrDefaultAsync(i => i.ArchiveId == claimed.ArchiveId);
        // 去重条目（.ref）要连带把 canonical 的记录路径一起下发：
        // 存储根换过之后，canonical 内容可能还在旧根里，Agent 只有按"记录路径"读才找得到。
        string? dedupCanonicalId = null, dedupCanonicalPath = null, dedupCanonicalManifest = null;
        if (item != null && item.IsDeduplicated && !string.IsNullOrWhiteSpace(item.Sha256))
        {
            var cref = await _db.ArchiveContentRefs.AsNoTracking()
                .FirstOrDefaultAsync(r => r.Sha256 == item.Sha256);
            if (cref != null)
            {
                dedupCanonicalId = cref.CanonicalArchiveId;
                dedupCanonicalPath = cref.CanonicalStoragePath;
                dedupCanonicalManifest = await _db.ArchiveItems.AsNoTracking()
                    .Where(i => i.ArchiveId == cref.CanonicalArchiveId)
                    .Select(i => i.ManifestPath).FirstOrDefaultAsync();
            }
        }
        if (item != null)
        {
            // 只有归档/还原会改变 item 状态；RemovePlaceholder 等"清理类"任务保持 Disposed，绝不翻回去。
            if (claimed.JobType == "Archive") item.Status = "Archiving";
            else if (claimed.JobType == "Restore") item.Status = "Restoring";
        }
        await _db.SaveChangesAsync();

        return ("Ok", new
        {
            jobId = claimed.Id, claimed.JobType, claimed.ArchiveId, claimed.ClaimVersion,
            // requestedByLogin：还原任务的请求人（PRD v3 R9/R11——Agent 侧用它复核"用户对原库权限"）
            item = item == null ? null : new
            {
                item.SiteUrl, item.OriginalUrl, item.FileName, item.FileLength, item.ModifiedTime, item.ShortcutUrl,
                requestedByLogin = job.RequestedBy,
                sha256 = item.Sha256,
                // 记录路径（2026-09-23）：Agent 优先按它读，避免"换存储根后老归档还原不了"
                storagePath = item.StoragePath,
                manifestPath = item.ManifestPath
            },
            dedupCanonicalArchiveId = dedupCanonicalId,
            dedupCanonicalStoragePath = dedupCanonicalPath,
            dedupCanonicalManifestPath = dedupCanonicalManifest,
            conflictMode = job.TargetOverridePath,
            storageRoot,        // 单一真相源：Agent 据此写入，不用自身配置
            storageBackend,
            encryptionEnabled,
            restoreUrlBase,
            shortcutMode,
            placeholderMode,    // PRD v3 R8：占位模式（默认保原名）
            openUrlBase
        });
    }

    /// <summary>
    /// 原子领取：UPDATE TOP(1) ... WITH (UPDLOCK, READPAST) ... OUTPUT INSERTED。
    /// 同一 SQL 语句内完成"锁定 + 条件重评估 + 状态翻转 + 令牌递增"，并发下天然无重复领取。
    /// 用 ADO.NET 执行（EF SqlQueryRaw 仅允许 SELECT；此语句返回 OUTPUT 结果集）。
    /// </summary>
    private async Task<ClaimedRow?> ClaimAtomicallyAsync(string agentId, TimeSpan lease, string? siteUrl)
    {
        var conn = _db.Database.GetDbConnection();
        var close = conn.State != System.Data.ConnectionState.Open;
        if (close) await conn.OpenAsync();
        try
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE TOP (1) [archive_job] WITH (UPDLOCK, READPAST)
                SET [lease_owner] = @agentId,
                    [lease_until] = DATEADD(second, @leaseSeconds, SYSUTCDATETIME()),
                    [status] = N'Running',
                    [claim_version] = [claim_version] + 1,
                    [started_at] = ISNULL([started_at], SYSUTCDATETIME())
                OUTPUT INSERTED.[id], INSERTED.[job_type], INSERTED.[archive_id], INSERTED.[claim_version]
                WHERE (@siteUrl IS NULL OR [site_url] = @siteUrl)
                  AND (([status] IN (N'ArchivePending', N'RestoreRequested') AND ([lease_until] IS NULL OR [lease_until] < SYSUTCDATETIME()))
                       OR ([status] = N'Running' AND [lease_until] < SYSUTCDATETIME()))
                """;
            var p = cmd.CreateParameter(); p.ParameterName = "@agentId"; p.Value = agentId; cmd.Parameters.Add(p);
            p = cmd.CreateParameter(); p.ParameterName = "@leaseSeconds"; p.Value = (int)lease.TotalSeconds; cmd.Parameters.Add(p);
            p = cmd.CreateParameter(); p.ParameterName = "@siteUrl";
            p.Value = siteUrl ?? (object)DBNull.Value; p.Size = 1000; cmd.Parameters.Add(p);
            await using var reader = await cmd.ExecuteReaderAsync();
            if (!await reader.ReadAsync()) return null;
            return new ClaimedRow(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetInt32(3));
        }
        finally
        {
            if (close) await conn.CloseAsync();
        }
    }

    private sealed record ClaimedRow(long Id, string JobType, string ArchiveId, int ClaimVersion);

    /// <summary>
    /// PRD v3 R6：按 Agent 已登记网站集集合原子领取（`archive_agent_site` 子查询过滤，避免拼接 IN 参数）。
    /// 与单站点版本同为单条 UPDATE + UPDLOCK/READPAST，跨服务器并发下同一任务至多被领取一次。
    /// </summary>
    private async Task<ClaimedRow?> ClaimAtomicallyForAgentSitesAsync(string agentId, TimeSpan lease)
    {
        var conn = _db.Database.GetDbConnection();
        var close = conn.State != System.Data.ConnectionState.Open;
        if (close) await conn.OpenAsync();
        try
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE TOP (1) [archive_job] WITH (UPDLOCK, READPAST)
                SET [lease_owner] = @agentId,
                    [lease_until] = DATEADD(second, @leaseSeconds, SYSUTCDATETIME()),
                    [status] = N'Running',
                    [claim_version] = [claim_version] + 1,
                    [started_at] = ISNULL([started_at], SYSUTCDATETIME())
                OUTPUT INSERTED.[id], INSERTED.[job_type], INSERTED.[archive_id], INSERTED.[claim_version]
                WHERE [site_url] IN (SELECT [site_url] FROM [archive_agent_site] WHERE [agent_id] = @agentId)
                  AND (([status] IN (N'ArchivePending', N'RestoreRequested') AND ([lease_until] IS NULL OR [lease_until] < SYSUTCDATETIME()))
                       OR ([status] = N'Running' AND [lease_until] < SYSUTCDATETIME()))
                """;
            var p = cmd.CreateParameter(); p.ParameterName = "@agentId"; p.Value = agentId; cmd.Parameters.Add(p);
            p = cmd.CreateParameter(); p.ParameterName = "@leaseSeconds"; p.Value = (int)lease.TotalSeconds; cmd.Parameters.Add(p);
            await using var reader = await cmd.ExecuteReaderAsync();
            if (!await reader.ReadAsync()) return null;
            return new ClaimedRow(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetInt32(3));
        }
        finally
        {
            if (close) await conn.CloseAsync();
        }
    }

    /// <summary>Agent 进度上报：记录已处理字节数（并按两次上报差值计算吞吐 bytes/s），并顺延租约避免长任务被其他 Agent 抢占。</summary>
    public async Task<bool> JobProgressAsync(long jobId, JobProgressRequest req)
    {
        var job = await _db.ArchiveJobs.FirstOrDefaultAsync(j => j.Id == jobId);
        if (job == null) return false;
        if (!IsCurrentLease(job, req.AgentId, req.ClaimVersion)) return false;

        // PRD V1.1 R5：吞吐 = (本次字节 - 上次字节) / 时间差；需要旧值，先算后写
        var now = _clock.UtcNow;
        if (job.LastProgressAt.HasValue && job.LastProgressAt.Value < now)
        {
            var elapsed = (now - job.LastProgressAt.Value).TotalSeconds;
            var delta = req.BytesProcessed - job.BytesProcessed;
            if (elapsed > 0 && delta >= 0) job.BytesPerSecond = (long)(delta / elapsed);
        }

        job.BytesProcessed = req.BytesProcessed;
        job.ProgressNote = req.Note;
        job.LastProgressAt = now;
        if (job.LeaseUntil != null && job.LeaseUntil < now.AddMinutes(5))
            job.LeaseUntil = now.AddMinutes(5);

        await _db.SaveChangesAsync();
        return true;
    }

    public async Task<bool> JobCompleteAsync(long jobId, JobCompleteRequest req, string actor)
    {
        var job = await _db.ArchiveJobs.FirstOrDefaultAsync(j => j.Id == jobId);
        if (job == null) return false;
        if (!IsCurrentLease(job, req.AgentId, req.ClaimVersion)) return false;
        var item = await _db.ArchiveItems.FirstOrDefaultAsync(i => i.ArchiveId == job.ArchiveId);

        job.Status = "Completed";
        job.FinishedAt = _clock.UtcNow;
        if (item != null)
        {
            if (job.JobType == "Archive")
            {
                item.Status = "Archived";
                item.Sha256 = req.Sha256; item.StoragePath = req.StoragePath; item.ManifestPath = req.ManifestPath; item.ShortcutUrl = req.ShortcutUrl;
                item.ArchivedAt = _clock.UtcNow;
                await ApplyDedupAndExpiryAsync(item);
            }
            else if (job.JobType == "Restore")
            {
                item.Status = "Restored";
                item.RestoredAt = _clock.UtcNow;
            }
            // RemovePlaceholder：只清理 SP 占位，item 保持 Disposed（不覆盖状态）
        }
        _db.ArchiveEvents.Add(Event(job.ArchiveId, jobId,
            job.JobType == "RemovePlaceholder" ? "PlaceholderRemoved" : (item?.Status ?? "Completed"),
            actor, "Agent", job.JobType == "RemovePlaceholder" ? "SharePoint 占位已删除" : "任务完成"));
        await _db.SaveChangesAsync();
        return true;
    }

    public async Task<bool> JobFailAsync(long jobId, JobFailRequest req, string actor)
    {
        var job = await _db.ArchiveJobs.FirstOrDefaultAsync(j => j.Id == jobId);
        if (job == null) return false;
        if (!IsCurrentLease(job, req.AgentId, req.ClaimVersion)) return false;
        var item = await _db.ArchiveItems.FirstOrDefaultAsync(i => i.ArchiveId == job.ArchiveId);

        job.RetryCount++;
        job.ErrorCode = req.ErrorCode;
        job.ErrorMessage = req.ErrorMessage;

        // 现场缺陷（2026-09-23，真机复现）：原来**不看错误码**一律重试到 MaxRetry。
        // 以"无权限用户请求还原"为例：Agent 已经判定 PermissionDenied（不可能自愈），
        // 中心仍按 30s/60s 退避重试 3 次，界面上一段时间显示"重试中"，
        // 而 HashMismatch（内容损坏）等错误重试更是毫无意义且反复读存储。
        // 判定与 Agent 侧共用 RetryPolicy 的同一份清单：不可重试的错误直接落终态。
        var retryable = true;
        if (!string.IsNullOrWhiteSpace(req.ErrorCode) &&
            Enum.TryParse<ArchiveResultCode>(req.ErrorCode, ignoreCase: true, out var failCode))
        {
            retryable = RetryPolicy.IsRetryableCode(failCode);
        }

        if (retryable && job.RetryCount <= job.MaxRetry)
        {
            // 重新入队等待重试。
            //
            // 现场缺陷（2026-09-22，.16 还原任务 #23685 实测）：原来这里把 lease_until 清空，
            // 而 claim 的 WHERE 条件是「Pending 且 (lease_until IS NULL OR lease_until < now)」，
            // 于是任务**立刻**又可被领取 —— Agent 在 0.1 秒内连领 3 次、把重试次数瞬间烧完，
            // 一个本可自愈的瞬态错误（存储抖动/文件被占用）直接变成"永久失败"；
            // 批次性故障下会把每一条任务都瞬间烧成失败。
            // 现在用 lease_until 当"下次可领时间"做指数退避（30s/60s/120s…，上限 10 分钟），无需改表结构。
            job.Status = job.JobType == "Archive" ? "ArchivePending" : "RestoreRequested";
            job.LeaseOwner = null;
            var backoffSeconds = Math.Min(600, 30 * (int)Math.Pow(2, Math.Max(0, job.RetryCount - 1)));
            job.LeaseUntil = _clock.UtcNow.AddSeconds(backoffSeconds);
            // RemovePlaceholder 是"清理类"任务：重试期间不得把已 Disposed 的条目翻回去
            if (item != null && job.JobType != "RemovePlaceholder")
                item.Status = job.JobType == "Archive" ? "ArchivePending" : "RestoreRequested";
        }
        else
        {
            job.Status = "Failed";
            job.FinishedAt = _clock.UtcNow;
            if (item != null && job.JobType != "RemovePlaceholder")
                item.Status = job.JobType == "Archive" ? "ArchiveFailed" : "RestoreFailed";
        }

        _db.ArchiveEvents.Add(Event(job.ArchiveId, jobId, "Failed", actor, "Agent", $"{req.ErrorCode}:{req.ErrorMessage}"));
        await _db.SaveChangesAsync();
        if (job.Status == "Failed" && item != null)   // 仅终态失败（重试耗尽）才告警，避免重试中途刷屏
            await NotifyFailureAsync(item, job.JobType, req.ErrorCode, req.ErrorMessage);
        return true;
    }

    /// <summary>单进程执行任务（演示/集成测试用，模拟 Agent 执行）。</summary>
    public async Task<JobOutcome?> ExecuteJobInProcessAsync(long jobId, string actor)
    {
        var job = await _db.ArchiveJobs.FirstOrDefaultAsync(j => j.Id == jobId);
        if (job == null) return null;
        var item = await _db.ArchiveItems.FirstOrDefaultAsync(i => i.ArchiveId == job.ArchiveId);
        if (item == null) return null;

        // ★ 生产必须由服务器上的 Agent 执行（SOM）。中心进程注册的是 LocalFileSharePointGateway（本地模拟目录），
        //   在它上面"执行"只会把文件写进模拟目录、却把状态标成 Archived/Restored —— 用户在前端看到"成功"，
        //   而 SharePoint 里其实什么都没发生（2026-09-22 现场实测：还原门户点"还原到原位置"，
        //   中心条目变 Restored，但 SP 里文件仍是 500 字节占位）。所以这里默认**拒绝执行**，
        //   让任务留在队列里由 Agent 领取；只有显式打开 Archive:AllowInProcessJobExecution（仅演示/验收）才放行。
        var allowInProcess = _config?.GetValue("Archive:AllowInProcessJobExecution", false) ?? false;
        if (_sp is LocalFileSharePointGateway && !allowInProcess)
        {
            return new JobOutcome
            {
                Success = false,
                Code = ArchiveResultCode.CenterGatewayUnavailable,
                NewStatus = job.JobType == "Archive" ? ArchiveItemStatus.ArchivePending : ArchiveItemStatus.RestoreRequested,
                Message = "中心未配置 SharePoint 访问通道（当前是本地模拟网关）：归档/还原一律由服务器上的 Agent 执行。" +
                          "任务已提交，请等待 Agent 领取（通常 5-15 秒）；如需在中心进程内直接执行（仅演示/验收），" +
                          "请显式设置 Archive:AllowInProcessJobExecution=true。"
            };
        }

        job.Status = "Running"; job.StartedAt ??= _clock.UtcNow;
        item.Status = job.JobType == "Archive" ? "Archiving" : "Restoring";
        await _db.SaveChangesAsync();

        JobOutcome outcome;
        if (job.JobType == "Archive")
        {
            var runner = new ArchiveJobRunner(_sp, _storage, _clock);
            outcome = await runner.RunArchiveAsync(new ArchiveWorkItem
            {
                ArchiveId = item.ArchiveId, FarmId = item.FarmId ?? "FARM", SiteUrl = item.SiteUrl ?? "",
                ServerRelativeUrl = item.OriginalUrl ?? "", ListServerRelativeUrl = DirOf(item.OriginalUrl), FileName = item.FileName ?? "",
                ExpectedLength = item.FileLength, ExpectedModifiedUtc = item.ModifiedTime ?? default,
                RestoreUrlBase = await ResolveRestoreUrlBaseAsync(), // 占位快捷方式 → 用户端还原页（取可在线编辑的有效值）
                ShortcutMode = ResolveShortcutMode(),
                OpenUrlBase = await ResolveOpenUrlBaseAsync()   // 占位里的只读打开入口（同样取可在线编辑的有效值）
            });
            if (outcome.Success)
            {
                item.Status = "Archived"; item.Sha256 = outcome.Sha256; item.StoragePath = outcome.StoragePath;
                item.ManifestPath = outcome.ManifestPath; item.ShortcutUrl = outcome.ShortcutUrl; item.ArchivedAt = _clock.UtcNow;
                await ApplyDedupAndExpiryAsync(item);
                job.Status = "Completed"; job.FinishedAt = _clock.UtcNow;
            }
            else
            {
                item.Status = "ArchiveFailed"; job.Status = "Failed"; job.ErrorCode = outcome.Code.ToString(); job.ErrorMessage = outcome.Message; job.FinishedAt = _clock.UtcNow;
            }
        }
        else
        {
            var runner = new RestoreJobRunner(_sp, _storage, _clock);
            outcome = await runner.RunRestoreAsync(new RestoreWorkItem
            {
                ArchiveId = item.ArchiveId, TargetSiteUrl = item.SiteUrl ?? "", TargetServerRelativeUrl = item.OriginalUrl ?? "",
                RequestedByLogin = job.RequestedBy ?? actor, ShortcutUrl = item.ShortcutUrl, ConflictMode = ParseConflict(job.TargetOverridePath)
            });
            if (outcome.Success)
            {
                item.Status = "Restored"; item.RestoredAt = _clock.UtcNow; job.Status = "Completed"; job.FinishedAt = _clock.UtcNow;
            }
            else
            {
                item.Status = "RestoreFailed"; job.Status = "Failed"; job.ErrorCode = outcome.Code.ToString(); job.ErrorMessage = outcome.Message; job.FinishedAt = _clock.UtcNow;
            }
        }

        _db.ArchiveEvents.Add(Event(item.ArchiveId, jobId, item.Status, actor, "Agent", outcome.Success ? "执行成功" : ("执行失败：" + outcome.Message)));
        await _db.SaveChangesAsync();
        if (!outcome.Success)
            await NotifyFailureAsync(item, job.JobType, outcome.Code.ToString(), outcome.Message);
        return outcome;
    }

    /// <summary>归档/还原终态失败时发事件邮件（复用通知管道；未启用/未配置时静默）。</summary>
    private async Task NotifyFailureAsync(ArchiveItem item, string jobType, string? code, string? message)
    {
        if (_config == null) return;
        var defaults = new NotificationOptions();
        _config.GetSection("Monitoring:Notification").Bind(defaults);
        var isArchive = string.Equals(jobType, "Archive", StringComparison.OrdinalIgnoreCase);
        var who = item.FileName ?? item.ArchiveId;
        var note = EventNotifier.Event(
            isArchive ? "ARCHIVE_FAILED" : "RESTORE_FAILED",
            isArchive ? "归档失败" : "还原失败",
            AlertLevel.Red, "Archive", who,
            $"{(isArchive ? "归档" : "还原")}失败：{who}（{code}）{message}",
            _clock.UtcNow,
            detail: $"ArchiveId={item.ArchiveId}；Site={item.SiteUrl}；Url={item.OriginalUrl}；Code={code}；Msg={message}");
        await EventNotifier.SendEventAsync(_db, defaults, note, null);
    }

    // —— 辅助 ——
    private void TransitionItem(ArchiveItem item, ArchiveItemStatus to)
    {
        var from = Enum.Parse<ArchiveItemStatus>(item.Status);
        ArchiveStateMachine.EnsureTransition(from, to);
        item.Status = to.ToString();
    }

    // ===================== DocPreview 写回（PRD v3.1 §9：由业务系统决定版本与并发）=====================

    /// <summary>写回结果：ok / 状态码 / 说明 / 新大小 / 新旧 SHA256 / 旧内容备份路径。</summary>
    public sealed record WriteBackResult(bool Ok, int Status, string Message,
        long Size = 0, string? Sha256 = null, string? PreviousSha256 = null, string? BackupPath = null,
        long PreviousSize = 0, double SizeRatio = 0, string? SizeWarning = null,
        int NormalizedEntries = 0, long NormalizedSavedBytes = 0, string? NormalizeNote = null);

    /// <summary>
    /// 用 DocPreview 编辑后的内容替换归档内容。
    /// 现场要求（"确保成功、可回退、可追溯"）：
    ///   · 乐观并发：DocPreview 会把改前 SHA256 放在 X-Base-Sha256，不一致直接 409（不静默覆盖）；
    ///   · 先备份旧 .bin（.bak-yyyyMMddHHmmss）再写，写坏可人工回退；
    ///   · 走 storage 的 staging + commit（与归档写入同一套原子流程）；
    ///   · 更新长度/SHA256/修改时间/编辑者，并写 ArchiveEvent + 审计。
    /// </summary>
    public async Task<WriteBackResult> WriteBackArchiveContentAsync(
        string archiveId, byte[] content, string actor, string? baseSha256, string? clientIp)
    {
        var item = await _db.ArchiveItems.FirstOrDefaultAsync(i => i.ArchiveId == archiveId);
        if (item == null) return new WriteBackResult(false, 404, "归档项不存在");

        var previous = item.Sha256;
        if (!string.IsNullOrWhiteSpace(baseSha256) && !string.IsNullOrWhiteSpace(previous) &&
            !string.Equals(baseSha256, previous, StringComparison.OrdinalIgnoreCase))
        {
            return new WriteBackResult(false, 409,
                $"内容已被他人修改（当前 {Short(previous)}，本次基于 {Short(baseSha256)}），已拒绝覆盖，请重新打开编辑页");
        }

        var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(content)).ToLowerInvariant();

        // 写回前的 OOXML 归一化（2026-09-23）：编辑器保存会把原包媒体再存一份（实测 5MB→10MB/1.99x，
        // 且被撑大的文件编辑器自己都打不开）。这里只做**保守剥离**：删掉"包内没人引用、且与某个被引用件
        // 字节完全相同"的 media 副本；任何自检不通过都原样保留（见 OoxmlMediaNormalizer 的注释）。
        var normalize = OoxmlMediaNormalizer.Normalize(content);
        if (normalize.Changed)
        {
            content = normalize.Content;
            sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(content)).ToLowerInvariant();
        }

        // 现场缺陷（2026-09-23，真机浏览器 E2E 复现）：编辑器保存出来的 OOXML 会**把原包里的媒体再存一份**——
        // 实测 功能介绍.docx：编辑前后 17 张图（无重复）→ 35 条媒体 / 17 组内容完全相同，
        // 体积 4.99MB → 10.03MB（正好翻倍）。归档系统里"每次编辑体积翻倍"是不能接受的静默膨胀，
        // 所以这里把"体积异常放大"记录成事件与审计并在响应里回传；
        // 另给一个可选硬阈值 Archive:WriteBackMaxGrowthRatio（默认 0=不拦，只告警），
        // 配成比如 3 就表示"超过原体积 3 倍直接拒绝写回"。
        var previousSize = item.FileLength;
        double sizeRatio = previousSize > 0 ? (double)content.Length / previousSize : 0;
        var growthLimit = 0d;
        if (_config is not null && double.TryParse(_config["Archive:WriteBackMaxGrowthRatio"], out var configured))
            growthLimit = configured;
        var sizeWarning = sizeRatio >= 1.5 && content.Length - previousSize > 1_048_576
            ? $"写回体积异常放大：{previousSize:n0}B → {content.Length:n0}B（{sizeRatio:F2}x），疑似编辑器重复打包媒体；已留旧版备份，可在归档页回退"
            : null;
        if (growthLimit > 1 && sizeRatio > growthLimit)
        {
            return new WriteBackResult(false, 413,
                $"写回体积超过上限（{sizeRatio:F2}x > 配置上限 {growthLimit:F2}x），已拒绝以免归档膨胀；" +
                "如是正常编辑请调高 Archive:WriteBackMaxGrowthRatio",
                PreviousSize: previousSize, SizeRatio: sizeRatio);
        }

        string? backup = null;
        try
        {
            var path = _storage.GetStoragePath(archiveId);
            if (File.Exists(path))
            {
                backup = path + ".bak-" + DateTime.Now.ToString("yyyyMMddHHmmss");
                File.Copy(path, backup, overwrite: true);
            }
            await using (var write = await _storage.OpenStagingWriteAsync(archiveId))
                await write.WriteAsync(content);
            if (!await _storage.CommitAsync(archiveId))
                return new WriteBackResult(false, 500, "提交归档内容失败（commit 返回 false）");
        }
        catch (Exception ex)
        {
            return new WriteBackResult(false, 500, "写回归档内容失败：" + ex.Message);
        }

        item.FileLength = content.Length;
        item.Sha256 = sha;
        item.Editor = actor;
        item.ModifiedTime = _clock.UtcNow;

        // 现场缺陷（2026-09-23，真机复现）：写回只更新了内容与中心记录，**没有刷新归档清单**（.json），
        // 而还原侧的完整性校验以清单哈希为准 → 编辑过的归档文件还原时稳定报 HashMismatch（改了却还原不回来）。
        // 这里把清单也刷新成当前内容；清单缺失时按记录补一份。失败只记事件、不阻断写回。
        try
        {
            var manifest = await _storage.ReadManifestAsync(archiveId).ConfigureAwait(false) ?? new Manifest
            {
                ArchiveId = archiveId,
                FarmId = item.FarmId,
                SiteUrl = item.SiteUrl,
                OriginalServerRelativeUrl = item.OriginalUrl,
                FileName = item.FileName,
                ShortcutUrl = item.ShortcutUrl,
                Status = "Archived"
            };
            manifest.Sha256 = sha;
            manifest.Length = content.Length;
            manifest.Editor = actor;
            manifest.Modified = _clock.UtcNow;
            await _storage.WriteManifestAsync(manifest).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _db.ArchiveEvents.Add(Event(archiveId, null, "WriteBackManifestUpdateFailed", actor, "API",
                "写回后刷新清单失败（还原校验可能因此失败）：" + ex.Message));
        }

        _db.ArchiveEvents.Add(Event(archiveId, null, "DocPreviewWriteBack", actor, "DocPreview",
            $"size={content.Length},sha256={Short(sha)},prev={Short(previous)}"));
        if (normalize.Changed)
        {
            // 归一化必须留痕：运维要知道"写回来的字节被我们改过"（改了哪些、省了多少）
            _db.ArchiveEvents.Add(Event(archiveId, null, "WriteBackNormalized", actor, "API",
                normalize.Note ?? $"写回前归一化：移除 {normalize.RemovedEntries} 个重复媒体副本"));
        }
        if (sizeWarning is not null)
        {
            _db.ArchiveEvents.Add(Event(archiveId, null, "WriteBackSizeAnomaly", actor, "API", sizeWarning));
        }
        await _db.SaveChangesAsync();
        await _audit.WriteAsync(actor, "WriteBackArchiveContent", "ArchiveItem", archiveId,
            $"size={content.Length},prevSize={previousSize},ratio={sizeRatio:F2},normalized={normalize.RemovedEntries}," +
            $"normalizedSaved={normalize.SavedBytes},sha256={sha},prev={previous},baseSha={baseSha256},backup={backup},ip={clientIp}");

        return new WriteBackResult(true, 200, "ok", content.Length, sha, previous, backup,
            previousSize, sizeRatio, sizeWarning, normalize.RemovedEntries, normalize.SavedBytes, normalize.Note);
    }

    private static string Short(string? sha) =>
        string.IsNullOrEmpty(sha) ? "(空)" : sha.Length <= 12 ? sha : sha[..12];

    private ArchiveEvent Event(string? archiveId, long? jobId, string type, string actor, string source, string msg)
        => new() { ArchiveId = archiveId, JobId = jobId, EventType = type, Actor = actor, Source = source, Message = msg, CreatedAt = _clock.UtcNow };

    private static bool IsCurrentLease(ArchiveJob job, string? agentId, int claimVersion)
        => string.Equals(job.Status, "Running", StringComparison.OrdinalIgnoreCase)
           && !string.IsNullOrWhiteSpace(agentId)
           && string.Equals(job.LeaseOwner, agentId, StringComparison.OrdinalIgnoreCase)
           && job.ClaimVersion == claimVersion;

    private Task<ArchiveJob?> FindActiveJobAsync(string archiveId, string jobType)
    {
        // 注意：这里必须用 List<string>，不能用数组（同 ScanPolicyAsync 的现场修复）：
        // .NET 10 编译器会把「数组.Contains(x)」解析成 MemoryExtensions.Contains(ReadOnlySpan<T>, T)，
        // EF Core 8 在参数提取阶段翻译不了该重载，会抛
        //   TypeLoadException: GenericArguments[1], 'System.ReadOnlySpan`1[System.String]' violates the constraint
        // 现场表现就是「归档 / 还原」按钮 500（任务建不出来）。
        var statuses = string.Equals(jobType, "Archive", StringComparison.OrdinalIgnoreCase)
            ? new List<string> { "ArchivePending", "Running" }
            : new List<string> { "RestoreRequested", "Running" };
        return _db.ArchiveJobs
            .Where(j => j.ArchiveId == archiveId && j.JobType == jobType && statuses.Contains(j.Status))
            .OrderByDescending(j => j.Id)
            .FirstOrDefaultAsync();
    }

    private string NewArchiveId() => "ARC-" + _clock.UtcNow.ToString("yyyyMMdd") + "-" + Guid.NewGuid().ToString("N").Substring(0, 10);

    private static ConflictMode ParseConflict(string? s)
        => Enum.TryParse<ConflictMode>(s, true, out var m) ? m : ConflictMode.Rename;

    private static string DirOf(string? url)
    {
        if (string.IsNullOrEmpty(url)) return "";
        var i = url!.LastIndexOf('/');
        return i > 0 ? url.Substring(0, i) : url;
    }

    private static ArchivePolicySpec ToSpec(ArchivePolicy p)
    {
        var sitePath = SitePathOf(p.ScopeSiteUrl);
        var folder = NormalizeFolder(p.FolderPath, sitePath);
        return new ArchivePolicySpec
        {
            PolicyId = p.Id,
            ScopeSiteUrl = p.ScopeSiteUrl ?? "",
            FolderServerRelativeUrl = folder,
            ListServerRelativeUrl = folder,
            LastModifiedDays = p.LastModifiedDays,
            CreatedDays = p.CreatedDays,
            MinFileSizeBytes = (long)(p.MinFileSizeMb ?? 0) * 1024 * 1024,
            MaxFileSizeBytes = (long)(p.MaxFileSizeMb ?? 0) * 1024 * 1024,
            IncludeExtensions = ParseExtensions(p.IncludeExtensions),
            ExcludePaths = ParseList(p.ExcludePaths),
            ExcludeProtected = true,
            ExcludeSystemPaths = true,
            RecentModifyGuardDays = 7
        };
    }

    private static string SitePathOf(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return "/";
        return Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.AbsolutePath : url!;
    }

    private static string NormalizeFolder(string? folder, string sitePath)
    {
        if (string.IsNullOrWhiteSpace(folder)) return sitePath;
        if (folder!.StartsWith("/")) return folder;
        return sitePath.TrimEnd('/') + "/" + folder;
    }

    private static ISet<string> ParseExtensions(string? csv)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(csv)) return set;
        foreach (var e in csv!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            set.Add(e.StartsWith(".") ? e : "." + e);
        return set;
    }

    private static IList<string> ParseList(string? csv)
        => string.IsNullOrWhiteSpace(csv) ? new List<string>() : csv!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    /// <summary>PRD v3 A22：查询策略启用状态（null = 策略不存在）。手动扫描前用它拒绝已停用策略。</summary>
    public async Task<bool?> IsPolicyEnabledAsync(long policyId)
    {
        var p = await _db.ArchivePolicies.Where(x => x.Id == policyId).Select(x => (bool?)x.Enabled).FirstOrDefaultAsync();
        return p;
    }
}
