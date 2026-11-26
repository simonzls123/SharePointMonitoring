using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Monitoring.Api.Services;
using Monitoring.Infrastructure;
using Monitoring.Infrastructure.Entities;

namespace Monitoring.Api.Controllers;

[ApiController]
[Route("api/load-tests")]
public sealed class LoadTestsController : ApiControllerBase
{
    private readonly MonitoringDbContext _db;
    private readonly ReportExportService? _export;

    public LoadTestsController(MonitoringDbContext db, ReportExportService? export = null)
    {
        _db = db;
        _export = export;
    }

    [HttpGet]
    public async Task<IActionResult> List([FromQuery] int take = 50)
    {
        take = Math.Clamp(take, 1, 200);
        var runs = await _db.LoadTestRuns.AsNoTracking()
            .OrderByDescending(x => x.Id).Take(take).ToListAsync();
        var ids = runs.Select(x => x.Id).ToList();
        var counts = await _db.LoadTestSteps.AsNoTracking()
            .Where(x => ids.Contains(x.RunId))
            .GroupBy(x => x.RunId)
            .Select(g => new
            {
                RunId = g.Key,
                StepCount = g.Count(),
                MaxPassedPercent = g.Where(x => x.Status == "Pass" || x.Status == "Passed")
                    .Select(x => (int?)x.PercentOfTarget).Max(),
                MaxP95Ms = g.Select(x => (int?)x.P95Ms).Max()
            }).ToDictionaryAsync(x => x.RunId);
        return Ok(new
        {
            items = runs.Select(x => new
            {
                x.Id, x.Name, x.TargetUrl, x.ScenarioJson, x.TargetConcurrentUsers, x.Status,
                x.StartedUtc, x.FinishedUtc, x.CreatedBy, x.Notes, x.TestedVersion, x.SiteUrl,
                x.ContentLibrary, x.Bottleneck, x.Conclusion,
                stepCount = counts.GetValueOrDefault(x.Id)?.StepCount ?? 0,
                maxPassedPercent = counts.GetValueOrDefault(x.Id)?.MaxPassedPercent,
                maxP95Ms = counts.GetValueOrDefault(x.Id)?.MaxP95Ms
            })
        });
    }

    [HttpGet("{id:long}")]
    public async Task<IActionResult> Get(long id)
    {
        var run = await _db.LoadTestRuns.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id);
        if (run == null) return NotFound(new { message = "压测档案不存在" });
        var steps = await _db.LoadTestSteps.AsNoTracking().Where(x => x.RunId == id)
            .OrderBy(x => x.PercentOfTarget).ToListAsync();
        return Ok(new
        {
            run,
            steps,
            summary = new
            {
                stepCount = steps.Count,
                passedStepCount = steps.Count(x => x.Status is "Pass" or "Passed"),
                maxPassedPercent = steps.Where(x => x.Status is "Pass" or "Passed")
                    .Select(x => (int?)x.PercentOfTarget).Max(),
                maxP95Ms = steps.Select(x => (int?)x.P95Ms).Max(),
                maxErrorRate = steps.Count == 0 ? 0d : Math.Round(steps.Max(x =>
                    x.RequestCount <= 0 ? 0 : x.ErrorCount * 100d / x.RequestCount), 2)
            }
        });
    }

    [HttpPost]
    public async Task<IActionResult> Create([FromBody] LoadTestCreateRequest request)
    {
        if (!IsSystemAdmin) return ForbiddenResult();
        var error = ValidateCreate(request);
        if (error != null) return BadRequest(new { message = error });
        var run = new LoadTestRun
        {
            Name = request.Name.Trim(),
            TargetUrl = request.TargetUrl.Trim(),
            ScenarioJson = request.ScenarioJson,
            TargetConcurrentUsers = request.TargetConcurrentUsers,
            Status = "Draft",
            CreatedBy = Actor,
            Notes = request.Notes,
            TestedVersion = Truncate(request.TestedVersion, 100),
            SiteUrl = Truncate(request.SiteUrl, 1000),
            ContentLibrary = Truncate(request.ContentLibrary, 500)
        };
        _db.LoadTestRuns.Add(run);
        await _db.SaveChangesAsync();
        return CreatedAtAction(nameof(Get), new { id = run.Id }, new { run.Id });
    }

    [HttpPut("{id:long}")]
    public async Task<IActionResult> Update(long id, [FromBody] LoadTestCreateRequest request)
    {
        if (!IsSystemAdmin) return ForbiddenResult();
        var error = ValidateCreate(request);
        if (error != null) return BadRequest(new { message = error });
        var run = await _db.LoadTestRuns.FirstOrDefaultAsync(x => x.Id == id);
        if (run == null) return NotFound(new { message = "压测档案不存在" });
        if (run.Status == "Running")
            return Conflict(new { message = "运行中的压测档案不能修改" });
        run.Name = request.Name.Trim();
        run.TargetUrl = request.TargetUrl.Trim();
        run.ScenarioJson = request.ScenarioJson;
        run.TargetConcurrentUsers = request.TargetConcurrentUsers;
        run.Notes = request.Notes;
        run.TestedVersion = Truncate(request.TestedVersion, 100);
        run.SiteUrl = Truncate(request.SiteUrl, 1000);
        run.ContentLibrary = Truncate(request.ContentLibrary, 500);
        await _db.SaveChangesAsync();
        return Ok(new { run.Id });
    }

    [HttpPost("{id:long}/copy")]
    public async Task<IActionResult> Copy(long id)
    {
        if (!IsSystemAdmin) return ForbiddenResult();
        var source = await _db.LoadTestRuns.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id);
        if (source == null) return NotFound(new { message = "压测档案不存在" });
        var copy = new LoadTestRun
        {
            Name = Truncate(source.Name + "（副本）", 200) ?? "压测副本",
            TargetUrl = source.TargetUrl,
            ScenarioJson = source.ScenarioJson,
            TargetConcurrentUsers = source.TargetConcurrentUsers,
            Status = "Draft",
            CreatedBy = Actor,
            Notes = source.Notes,
            TestedVersion = source.TestedVersion,
            SiteUrl = source.SiteUrl,
            ContentLibrary = source.ContentLibrary
        };
        _db.LoadTestRuns.Add(copy);
        await _db.SaveChangesAsync();
        return CreatedAtAction(nameof(Get), new { id = copy.Id }, new { copy.Id });
    }

    [HttpDelete("{id:long}")]
    public async Task<IActionResult> Delete(long id)
    {
        if (!IsSystemAdmin) return ForbiddenResult();
        var run = await _db.LoadTestRuns.FirstOrDefaultAsync(x => x.Id == id);
        if (run == null) return NotFound(new { message = "压测档案不存在" });
        if (run.Status == "Running")
            return Conflict(new { message = "运行中的压测档案不能删除" });
        var steps = await _db.LoadTestSteps.Where(x => x.RunId == id).ToListAsync();
        if (steps.Count > 0) _db.LoadTestSteps.RemoveRange(steps);
        _db.LoadTestRuns.Remove(run);
        await _db.SaveChangesAsync();
        return NoContent();
    }

    [HttpPost("{id:long}/start")]
    public async Task<IActionResult> Start(long id)
    {
        if (!IsSystemAdmin) return ForbiddenResult();
        var run = await _db.LoadTestRuns.FirstOrDefaultAsync(x => x.Id == id);
        if (run == null) return NotFound(new { message = "压测档案不存在" });
        if (run.Status == "Running") return Conflict(new { message = "压测已经在运行" });
        if (run.Status is "Completed" or "Failed")
            return Conflict(new { message = "已结束的压测请先复制为新的场景再执行" });
        run.Status = "Running";
        run.StartedUtc = DateTime.UtcNow;
        run.FinishedUtc = null;
        run.Conclusion = null;
        run.Bottleneck = null;
        await _db.SaveChangesAsync();
        return Ok(new { run.Id, run.Status, run.StartedUtc });
    }

    [HttpPost("{id:long}/steps")]
    public async Task<IActionResult> AddStep(long id, [FromBody] LoadTestStepRequest request)
    {
        if (!IsSystemAdmin) return ForbiddenResult();
        var run = await _db.LoadTestRuns.FirstOrDefaultAsync(x => x.Id == id);
        if (run == null) return NotFound(new { message = "压测档案不存在" });
        if (request.PercentOfTarget <= 0 || request.Concurrency <= 0 || request.DurationSeconds <= 0)
            return BadRequest(new { message = "档位、并发和持续时间必须大于 0" });
        if (request.RequestCount < 0 || request.ErrorCount < 0 || request.ErrorCount > request.RequestCount)
            return BadRequest(new { message = "请求数/错误数必须有效且不能为负" });
        var step = await _db.LoadTestSteps.FirstOrDefaultAsync(x => x.RunId == id && x.PercentOfTarget == request.PercentOfTarget);
        if (step == null)
        {
            step = new LoadTestStep { RunId = id, PercentOfTarget = request.PercentOfTarget };
            _db.LoadTestSteps.Add(step);
        }
        step.Concurrency = request.Concurrency;
        step.DurationSeconds = request.DurationSeconds;
        var stepFinished = NormalizeUtc(request.FinishedUtc ?? DateTime.UtcNow);
        var stepStarted = NormalizeUtc(request.StartedUtc ?? stepFinished.AddSeconds(-request.DurationSeconds));
        if (stepStarted > stepFinished) stepStarted = stepFinished.AddSeconds(-request.DurationSeconds);
        step.StartedUtc = stepStarted;
        step.FinishedUtc = stepFinished;
        step.RequestCount = request.RequestCount;
        step.ErrorCount = request.ErrorCount;
        step.RpsAvg = Math.Max(0, request.RpsAvg);
        step.P50Ms = Math.Max(0, request.P50Ms);
        step.P75Ms = Math.Max(0, request.P75Ms);
        step.P95Ms = Math.Max(0, request.P95Ms);
        step.P99Ms = Math.Max(0, request.P99Ms);
        var correlated = await LoadTestResourceCorrelator.CorrelateAsync(_db, stepStarted, stepFinished);
        step.WfeCpuP95 = correlated.WfeCpuP95 ?? request.WfeCpuP95;
        step.SqlCpuP95 = correlated.SqlCpuP95 ?? request.SqlCpuP95;
        step.Status = request.Status ?? InferStepStatus(request);
        step.Notes = request.Notes;
        await _db.SaveChangesAsync();
        return Ok(new
        {
            step.Id, step.RunId, step.PercentOfTarget,
            step.StartedUtc, step.FinishedUtc, step.WfeCpuP95, step.SqlCpuP95, step.Status
        });
    }

    [HttpPost("{id:long}/finish")]
    public async Task<IActionResult> Finish(long id, [FromBody] LoadTestFinishRequest request)
    {
        if (!IsSystemAdmin) return ForbiddenResult();
        var run = await _db.LoadTestRuns.FirstOrDefaultAsync(x => x.Id == id);
        if (run == null) return NotFound(new { message = "压测档案不存在" });
        if (run.Status != "Running") return Conflict(new { message = "只有 Running 状态的压测可以结束" });
        var steps = await _db.LoadTestSteps.Where(x => x.RunId == id)
            .OrderBy(x => x.PercentOfTarget).ToListAsync();
        run.Status = request.Status is "Completed" or "Failed" ? request.Status : "Completed";
        run.FinishedUtc = DateTime.UtcNow;
        if (request.Notes != null) run.Notes = request.Notes;
        var failed = steps.Where(x => x.Status is "Failed" or "Fail").ToList();
        var passed = steps.Where(x => x.Status is "Pass" or "Passed").ToList();
        var worstWfe = steps.Where(x => x.WfeCpuP95.HasValue).Select(x => x.WfeCpuP95!.Value).DefaultIfEmpty().Max();
        var worstSql = steps.Where(x => x.SqlCpuP95.HasValue).Select(x => x.SqlCpuP95!.Value).DefaultIfEmpty().Max();
        run.Bottleneck = failed.Count > 0
            ? "错误/超时（首档 " + failed.OrderBy(x => x.PercentOfTarget).First().PercentOfTarget + "%）"
            : worstWfe >= 70 ? "WFE CPU"
            : worstSql >= 70 ? "SQL CPU"
            : steps.Any(x => x.P95Ms >= 3000) ? "请求延迟"
            : steps.Count == 0 ? "未执行分档" : null;
        var maxPassed = passed.Select(x => (int?)x.PercentOfTarget).Max();
        run.Conclusion = steps.Count == 0
            ? "没有分档数据，不能签发承载结论。"
            : maxPassed.HasValue
                ? $"通过至 {maxPassed}% 目标档位；限制层：{run.Bottleneck ?? "未触发安全阈值"}。本结论只适用于相同场景、数据和版本。"
                : $"未通过任何目标档位；限制层：{run.Bottleneck ?? "错误率或延迟超阈值"}。";
        if (run.Status == "Completed" && passed.Count == 0 && steps.Count > 0)
            run.Status = "Failed";
        await _db.SaveChangesAsync();
        return Ok(new
        {
            run.Id, run.Status, run.FinishedUtc, run.Bottleneck, run.Conclusion,
            passedSteps = passed.Count, failedSteps = failed.Count
        });
    }

    [HttpGet("compare")]
    public async Task<IActionResult> Compare([FromQuery] long[] ids)
    {
        ids = ids.Distinct().Take(5).ToArray();
        if (ids.Length is < 2 or > 5)
            return BadRequest(new { message = "ids 需要选择 2-5 个压测档案" });
        var idList = ids.ToList();
        var runs = await _db.LoadTestRuns.AsNoTracking().Where(x => idList.Contains(x.Id)).ToListAsync();
        if (runs.Count != ids.Length) return NotFound(new { message = "至少一个压测档案不存在" });
        var steps = await _db.LoadTestSteps.AsNoTracking().Where(x => idList.Contains(x.RunId)).ToListAsync();
        var orderedRuns = ids.Select(id => runs.Single(x => x.Id == id)).ToList();
        var percents = steps.Select(x => x.PercentOfTarget).Distinct().OrderBy(x => x).ToList();
        return Ok(new
        {
            runs = orderedRuns,
            rows = percents.Select(p => new
            {
                percentOfTarget = p,
                values = orderedRuns.Select(r =>
                {
                    var step = steps.FirstOrDefault(x => x.RunId == r.Id && x.PercentOfTarget == p);
                    return new
                    {
                        runId = r.Id, runName = r.Name,
                        concurrency = step?.Concurrency, rpsAvg = step?.RpsAvg,
                        p95Ms = step?.P95Ms, p99Ms = step?.P99Ms,
                        errorRate = step is null || step.RequestCount == 0
                            ? (double?)null
                            : Math.Round(step.ErrorCount * 100d / step.RequestCount, 2),
                        wfeCpuP95 = step?.WfeCpuP95, sqlCpuP95 = step?.SqlCpuP95,
                        status = step?.Status
                    };
                })
            })
        });
    }

    [HttpGet("{id:long}/export")]
    public async Task<IActionResult> Export(long id, [FromQuery] string format = "md")
    {
        if (_export == null) return StatusCode(503, new { message = "报告导出服务未配置" });
        var run = await _db.LoadTestRuns.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id);
        if (run == null) return NotFound(new { message = "压测档案不存在" });
        var steps = await _db.LoadTestSteps.AsNoTracking().Where(x => x.RunId == id)
            .OrderBy(x => x.PercentOfTarget).ToListAsync();
        var report = BuildReport(run, steps);
        try
        {
            var (content, contentType, fileName) = _export.Export(report, format, $"load-test-{run.Id}");
            return File(content, contentType, fileName);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            return StatusCode(503, new { message = ex.Message });
        }
    }

    private static ReportDocument BuildReport(LoadTestRun run, IReadOnlyList<LoadTestStep> steps)
    {
        var stepRows = steps.Select(x => new[]
        {
            x.PercentOfTarget + "%", x.Concurrency.ToString(), x.DurationSeconds.ToString(),
            x.RequestCount.ToString("N0"), x.ErrorCount.ToString("N0"),
            (x.RequestCount <= 0 ? 0 : Math.Round(x.ErrorCount * 100d / x.RequestCount, 2)) + "%",
            x.RpsAvg.ToString("N3"), x.P50Ms.ToString(), x.P75Ms.ToString(), x.P95Ms.ToString(), x.P99Ms.ToString(),
            x.WfeCpuP95?.ToString("N2") ?? "—", x.SqlCpuP95?.ToString("N2") ?? "—", x.Status,
            x.StartedUtc?.ToString("yyyy-MM-dd HH:mm:ss") ?? "—",
            x.FinishedUtc?.ToString("yyyy-MM-dd HH:mm:ss") ?? "—",
            x.Notes ?? string.Empty
        }).ToList();
        return new ReportDocument(
            "SharePoint 容量压测报告 · " + run.Name,
            $"档案 #{run.Id} · 目标并发 {run.TargetConcurrentUsers:N0}",
            run.Conclusion ?? "压测尚未结束，不能签发承载结论。",
            DateTime.UtcNow,
            new[]
            {
                new ReportSection("执行信息", null, new[]
                {
                    new ReportTable("档案", new[] { "字段", "值" }, new[]
                    {
                        new[] { "目标 URL", run.TargetUrl },
                        new[] { "站点", run.SiteUrl ?? "—" },
                        new[] { "内容库", run.ContentLibrary ?? "—" },
                        new[] { "受测版本", run.TestedVersion ?? "—" },
                        new[] { "创建人", run.CreatedBy ?? "—" },
                        new[] { "开始（UTC）", run.StartedUtc?.ToString("yyyy-MM-dd HH:mm:ss") ?? "—" },
                        new[] { "结束（UTC）", run.FinishedUtc?.ToString("yyyy-MM-dd HH:mm:ss") ?? "—" },
                        new[] { "限制层", run.Bottleneck ?? "—" }
                    })
                }),
                new ReportSection("分档结果", "通过/失败以实际状态码、错误率和延迟为准；资源列为压测窗口同期最高节点 P95。", new[]
                {
                    new ReportTable("分档明细",
                        new[] { "档位", "并发", "秒", "请求", "错误", "错误率", "RPS", "P50", "P75", "P95", "P99", "WFE CPU P95", "SQL CPU P95", "状态", "开始 UTC", "结束 UTC", "备注" },
                        stepRows)
                }),
                new ReportSection("场景", "场景配置原文用于复现；未执行的档位不会产生通过结论。", new[]
                {
                    new ReportTable("Scenario JSON", new[] { "内容" }, new[] { new[] { run.ScenarioJson ?? "{}" } })
                })
            },
            new Dictionary<string, string>
            {
                ["状态"] = run.Status,
                ["档案备注"] = run.Notes ?? "—"
            });
    }

    private static string? ValidateCreate(LoadTestCreateRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Name) || request.Name.Length > 200)
            return "name 不能为空且不能超过 200 字符";
        if (!Uri.TryCreate(request.TargetUrl, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https"))
            return "targetUrl 必须是 http/https 绝对地址";
        if (request.TargetConcurrentUsers <= 0)
            return "targetConcurrentUsers 必须大于 0";
        return null;
    }

    private static string InferStepStatus(LoadTestStepRequest request)
    {
        var errorRate = request.RequestCount <= 0 ? 100 : request.ErrorCount * 100d / request.RequestCount;
        return errorRate > 5 || request.P95Ms > 5000 ? "Failed" : "Pass";
    }

    private static DateTime NormalizeUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
    };

    private static string? Truncate(string? value, int max)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim().Length <= max ? value.Trim() : value.Trim()[..max];
}

public sealed record LoadTestCreateRequest(
    string Name, string TargetUrl, int TargetConcurrentUsers, string? ScenarioJson = null,
    string? Notes = null, string? TestedVersion = null, string? SiteUrl = null,
    string? ContentLibrary = null);

public sealed record LoadTestStepRequest(
    int PercentOfTarget, int Concurrency, int DurationSeconds, long RequestCount, long ErrorCount,
    decimal RpsAvg, int P50Ms, int P75Ms, int P95Ms, int P99Ms,
    DateTime? StartedUtc = null, DateTime? FinishedUtc = null,
    decimal? WfeCpuP95 = null, decimal? SqlCpuP95 = null, string? Status = null, string? Notes = null);

public sealed record LoadTestFinishRequest(string? Status = "Completed", string? Notes = null);
