using System.Text;
using Archive.Core;
using Archive.Core.Jobs;
using Archive.Core.Models;
using Archive.Core.Storage;

namespace Archive.Core.Tests;

public class StreamCopierTests
{
    [Fact]
    public async Task ComputeHash_MatchesKnownSha256()
    {
        // "hello" 的 SHA256 标准值
        using var ms = new MemoryStream(Encoding.ASCII.GetBytes("hello"));
        var hash = await StreamCopier.ComputeHashAsync(ms);
        Assert.Equal("2cf24dba5fb0a30e26e83b2ac5b9e29e1b161e5c1fa7425e73043362938b9824", hash);
    }

    [Fact]
    public async Task CopyAndHash_CopiesBytesAndComputesHash()
    {
        var data = Encoding.ASCII.GetBytes("hello");
        using var src = new MemoryStream(data);
        using var dest = new MemoryStream();
        var hash = await StreamCopier.CopyAndHashAsync(src, dest, new ArchiveRunnerOptions { BufferSize = 4096 });

        Assert.Equal(data, dest.ToArray());
        Assert.Equal("2cf24dba5fb0a30e26e83b2ac5b9e29e1b161e5c1fa7425e73043362938b9824", hash);
    }
}

public class ArchiveStateMachineTests
{
    [Theory]
    [InlineData(ArchiveItemStatus.Candidate, ArchiveItemStatus.ArchivePending, true)]
    [InlineData(ArchiveItemStatus.ArchivePending, ArchiveItemStatus.Archiving, true)]
    [InlineData(ArchiveItemStatus.Archiving, ArchiveItemStatus.Archived, true)]
    [InlineData(ArchiveItemStatus.Archived, ArchiveItemStatus.RestoreRequested, true)]
    [InlineData(ArchiveItemStatus.ArchiveFailed, ArchiveItemStatus.ArchivePending, true)]
    [InlineData(ArchiveItemStatus.Candidate, ArchiveItemStatus.Archived, false)]
    [InlineData(ArchiveItemStatus.Archived, ArchiveItemStatus.Archiving, false)]
    [InlineData(ArchiveItemStatus.Cancelled, ArchiveItemStatus.Archived, false)]
    public void CanTransition(ArchiveItemStatus from, ArchiveItemStatus to, bool expected)
    {
        Assert.Equal(expected, ArchiveStateMachine.CanTransition(from, to));
    }

    [Fact]
    public void EnsureTransition_ThrowsOnInvalid()
    {
        Assert.Throws<InvalidOperationException>(() =>
            ArchiveStateMachine.EnsureTransition(ArchiveItemStatus.Candidate, ArchiveItemStatus.Restored));
    }
}

public class RetryPolicyTests
{
    [Fact]
    public void IsRetryable_Classifies()
    {
        var p = new RetryPolicy();
        Assert.True(p.IsRetryable(ArchiveResultCode.StorageUnavailable));
        Assert.True(p.IsRetryable(ArchiveResultCode.ShortcutFailed));
        Assert.False(p.IsRetryable(ArchiveResultCode.FileChanged));
        Assert.False(p.IsRetryable(ArchiveResultCode.PermissionDenied));
        Assert.False(p.IsRetryable(ArchiveResultCode.HashMismatch));
    }

    [Fact]
    public void GetDelay_ExponentialBackoff()
    {
        var p = new RetryPolicy { BaseDelay = TimeSpan.FromSeconds(2), MaxDelay = TimeSpan.FromMinutes(2) };
        Assert.Equal(TimeSpan.FromSeconds(2), p.GetDelay(1));
        Assert.Equal(TimeSpan.FromSeconds(4), p.GetDelay(2));
        Assert.Equal(TimeSpan.FromSeconds(8), p.GetDelay(3));
    }

    [Fact]
    public async Task ExecuteAsync_RetriesRetryableThenSucceeds()
    {
        var p = new RetryPolicy { MaxRetries = 3 };
        var attempts = 0;
        var outcome = await p.ExecuteAsync((attempt, ct) =>
        {
            attempts++;
            return Task.FromResult(attempts < 3
                ? JobOutcome.Fail(ArchiveResultCode.StorageUnavailable, "暂时不可用", ArchiveItemStatus.ArchiveFailed)
                : JobOutcome.Ok(ArchiveItemStatus.Archived));
        }, delayFunc: (_, _) => Task.CompletedTask);

        Assert.True(outcome.Success);
        Assert.Equal(3, attempts);
    }

    [Fact]
    public async Task ExecuteAsync_StopsOnNonRetryable()
    {
        var p = new RetryPolicy { MaxRetries = 3 };
        var attempts = 0;
        var outcome = await p.ExecuteAsync((attempt, ct) =>
        {
            attempts++;
            return Task.FromResult(JobOutcome.Fail(ArchiveResultCode.FileChanged, "已变化", ArchiveItemStatus.ArchiveFailed));
        }, delayFunc: (_, _) => Task.CompletedTask);

        Assert.False(outcome.Success);
        Assert.Equal(1, attempts); // 不重试
    }
}
