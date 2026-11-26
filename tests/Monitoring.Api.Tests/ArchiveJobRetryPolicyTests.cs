using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Monitoring.Api.Services;
using Monitoring.Infrastructure;
using Monitoring.Infrastructure.Entities;
using Xunit;

namespace Monitoring.Api.Tests;

/// <summary>
/// 现场缺陷回归（2026-09-23 真机复现）：
/// 无权限用户发起还原时，Agent 已判定 `PermissionDenied`（不可能自愈），但中心 `JobFailAsync`
/// **不看错误码**，一律按 30s/60s 退避重试到 MaxRetry —— 任务在界面上长时间显示"重试中"，
/// HashMismatch 之类更会反复重读存储。现在中心与 Agent 共用 RetryPolicy 的同一份"可重试"清单：
/// 不可重试的错误码**直接落终态**（Failed + 条目 RestoreFailed/ArchiveFailed），可重试的仍入队。
/// </summary>
public class ArchiveJobRetryPolicyTests : IClassFixture<CustomWebApplicationFactory>
{
    private const string AgentToken = "test-agent-token-retry";
    private readonly CustomWebApplicationFactory _factory;

    public ArchiveJobRetryPolicyTests(CustomWebApplicationFactory factory) => _factory = factory;

    private async Task<long> SeedRestoreJobAsync(string archiveId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MonitoringDbContext>();

        if (!await db.AgentTokens.AnyAsync(t => t.AgentId == "AGENT-RETRY"))
        {
            db.AgentTokens.Add(new AgentToken
            {
                AgentId = "AGENT-RETRY",
                TokenHash = AgentAuthService.HashToken(AgentToken),
                Enabled = true,
                CreatedAt = DateTime.UtcNow
            });
        }
        db.ArchiveItems.Add(new ArchiveItem
        {
            ArchiveId = archiveId,
            FileName = "retry-probe.bin",
            FileLength = 1024,
            Status = "RestoreRequested",
            SiteUrl = "http://sp/sites/RetryTest",
            OriginalUrl = "/sites/RetryTest/Shared Documents/retry-probe.bin",
            ShortcutUrl = "/sites/RetryTest/Shared Documents/retry-probe.bin"
        });
        var job = new ArchiveJob
        {
            JobType = "Restore",
            ArchiveId = archiveId,
            // 必须是 Running + 租约持有者匹配，否则 JobFailAsync 的 IsCurrentLease 直接返回 false（404）
            Status = "Running",
            SiteUrl = "http://sp/sites/RetryTest",
            RequestedBy = "INSIGHT\\someone",
            RequestedAt = DateTime.UtcNow,
            MaxRetry = 3,
            LeaseOwner = "AGENT-RETRY",
            LeaseUntil = DateTime.UtcNow.AddMinutes(5),
            StartedAt = DateTime.UtcNow,
            ClaimVersion = 1
        };
        db.ArchiveJobs.Add(job);
        await db.SaveChangesAsync();
        return job.Id;
    }

    private async Task<(HttpStatusCode Code, string Status, string? ErrorCode, string ItemStatus, int RetryCount)>
        ReportFailAsync(long jobId, string errorCode)
    {
        var client = _factory.CreateClient();
        var body = JsonSerializer.Serialize(new { agentId = "AGENT-RETRY", claimVersion = 1, errorCode, errorMessage = errorCode });
        using var req = new HttpRequestMessage(HttpMethod.Post, $"/api/archive/agent/jobs/{jobId}/fail")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        req.Headers.Add("X-Agent-Token", AgentToken);
        var resp = await client.SendAsync(req);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MonitoringDbContext>();
        var job = await db.ArchiveJobs.AsNoTracking().FirstAsync(j => j.Id == jobId);
        var item = await db.ArchiveItems.AsNoTracking().FirstAsync(i => i.ArchiveId == job.ArchiveId);
        return (resp.StatusCode, job.Status, job.ErrorCode, item.Status, job.RetryCount);
    }

    [Fact]
    public async Task Fail_WithNonRetryableCode_GoesTerminalImmediately()
    {
        var jobId = await SeedRestoreJobAsync("ARC-RETRY-NOPERM-1");
        var r = await ReportFailAsync(jobId, "PermissionDenied");
        Assert.Equal(HttpStatusCode.OK, r.Code);
        Assert.Equal("Failed", r.Status);                 // 不重试
        Assert.Equal("RestoreFailed", r.ItemStatus);
        Assert.Equal(1, r.RetryCount);
    }

    [Fact]
    public async Task Fail_WithHashMismatch_AlsoGoesTerminal()
    {
        var jobId = await SeedRestoreJobAsync("ARC-RETRY-HASH-1");
        var r = await ReportFailAsync(jobId, "HashMismatch");
        Assert.Equal("Failed", r.Status);
        Assert.Equal("RestoreFailed", r.ItemStatus);
    }

    [Fact]
    public async Task Fail_WithRetryableCode_IsRequeued()
    {
        var jobId = await SeedRestoreJobAsync("ARC-RETRY-STORAGE-1");
        var r = await ReportFailAsync(jobId, "StorageUnavailable");
        Assert.Equal("RestoreRequested", r.Status);        // 仍然入队等重试
        Assert.Equal("RestoreRequested", r.ItemStatus);
        Assert.Equal(1, r.RetryCount);
    }
}
