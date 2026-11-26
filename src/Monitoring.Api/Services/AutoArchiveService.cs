using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Monitoring.Infrastructure;

namespace Monitoring.Api.Services;

public sealed record AutoArchiveResult(int Policies, int Picked, int Archived, int Failed, List<object> Items);

/// <summary>
/// 自动归档编排：对「自动归档」策略（AutoArchive=true，隐含免审批）下处于「已审批」的项，
/// 自动执行 归档→删源（复用 ArchiveService 的单进程执行器：重读校验 + SHA256 + 占位 + 校验后才删源）。
/// 护栏：每轮限额（Archive:AutoArchiveMaxFilesPerRun，默认 50）；保护文件由扫描器排除；全程写审计。
/// </summary>
public sealed class AutoArchiveService
{
    private readonly MonitoringDbContext _db;
    private readonly ArchiveService _archive;
    private readonly AuditService _audit;
    private readonly ILogger<AutoArchiveService>? _logger;

    public AutoArchiveService(MonitoringDbContext db, ArchiveService archive, AuditService audit, ILogger<AutoArchiveService>? logger = null)
    {
        _db = db; _archive = archive; _audit = audit; _logger = logger;
    }

    public async Task<AutoArchiveResult> RunOnceAsync(int maxFiles, string actor)
    {
        var autoPolicyIds = await _db.ArchivePolicies
            .Where(p => p.Enabled && p.AutoArchive).Select(p => p.Id).ToListAsync();
        if (autoPolicyIds.Count == 0)
            return new AutoArchiveResult(0, 0, 0, 0, new List<object>());

        var approved = await _db.ArchiveItems
            .Where(i => i.Status == "Approved" && i.PolicyId != null && autoPolicyIds.Contains(i.PolicyId.Value))
            .OrderBy(i => i.ArchiveId)
            .Take(Math.Max(1, maxFiles))
            .ToListAsync();

        int ok = 0, fail = 0;
        var results = new List<object>();
        foreach (var item in approved)
        {
            try
            {
                var job = await _archive.CreateArchiveJobAsync(item.ArchiveId, actor);
                if (job == null) { fail++; results.Add(new { item.ArchiveId, item.FileName, status = "Failed", message = "建任务失败" }); continue; }
                var outcome = await _archive.ExecuteJobInProcessAsync(job.Id, actor);
                if (outcome != null && outcome.Success) { ok++; results.Add(new { item.ArchiveId, item.FileName, status = "Archived" }); }
                else { fail++; results.Add(new { item.ArchiveId, item.FileName, status = "Failed", message = outcome?.Message }); }
            }
            catch (Exception ex)
            {
                fail++;
                _logger?.LogWarning(ex, "自动归档失败 {ArchiveId}", item.ArchiveId);
                results.Add(new { item.ArchiveId, item.FileName, status = "Failed", message = ex.Message });
            }
        }

        if (ok + fail > 0)
            await _audit.WriteAsync(actor, "AutoArchiveRun", "ArchivePolicy", string.Join(",", autoPolicyIds),
                $"picked={approved.Count},archived={ok},failed={fail},cap={maxFiles}");

        return new AutoArchiveResult(autoPolicyIds.Count, approved.Count, ok, fail, results);
    }
}

/// <summary>
/// 自动归档后台定时器（中心进程内）：按 Archive:AutoArchiveIntervalSeconds（默认 120s）轮询，
/// 对「自动归档」策略的已审批项执行归档。无自动归档策略时静默空跑。
/// </summary>
public sealed class AutoArchiveBackgroundService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IConfiguration _cfg;
    private readonly ILogger<AutoArchiveBackgroundService> _logger;

    public AutoArchiveBackgroundService(IServiceScopeFactory scopeFactory, IConfiguration cfg, ILogger<AutoArchiveBackgroundService> logger)
    {
        _scopeFactory = scopeFactory; _cfg = cfg; _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var intervalSec = int.TryParse(_cfg["Archive:AutoArchiveIntervalSeconds"], out var s) && s > 0 ? s : 120;
        var cap = int.TryParse(_cfg["Archive:AutoArchiveMaxFilesPerRun"], out var c) && c > 0 ? c : 50;
        try { await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken); } catch { return; } // 避开启动期

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var svc = scope.ServiceProvider.GetRequiredService<AutoArchiveService>();
                var r = await svc.RunOnceAsync(cap, "system:auto-archive");
                if (r.Archived + r.Failed > 0)
                    _logger.LogInformation("自动归档轮询：策略 {P}，归档 {A}，失败 {F}", r.Policies, r.Archived, r.Failed);
            }
            catch (Exception ex) { _logger.LogWarning(ex, "自动归档轮询失败"); }
            try { await Task.Delay(TimeSpan.FromSeconds(intervalSec), stoppingToken); } catch { break; }
        }
    }
}
