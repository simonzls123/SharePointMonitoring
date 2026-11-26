using Archive.Core.Models;

namespace Archive.Core.Jobs;

/// <summary>
/// 失败重试策略（指数退避）。对应设计文档 29.16.1。
/// 仅对暂时性错误（存储不可用、未知错误、快捷方式失败）重试；
/// 文件已变化、签出锁定、权限不足、哈希不匹配等确定性错误不重试。
/// </summary>
public sealed class RetryPolicy
{
    public int MaxRetries { get; set; } = 3;
    public TimeSpan BaseDelay { get; set; } = TimeSpan.FromSeconds(2);
    public TimeSpan MaxDelay { get; set; } = TimeSpan.FromMinutes(2);

    private static readonly HashSet<ArchiveResultCode> Retryable = new()
    {
        ArchiveResultCode.StorageUnavailable,
        ArchiveResultCode.ShortcutFailed,
        ArchiveResultCode.Unknown
    };

    public bool IsRetryable(ArchiveResultCode code) => Retryable.Contains(code);

    /// <summary>
    /// 静态版判定（中心侧复用同一份"可重试"清单，避免两处各写一套而漂移）。
    /// 现场缺陷（2026-09-23）：中心 JobFailAsync 原来**不看错误码**，一律重试到 MaxRetry ——
    /// 于是 PermissionDenied（权限不足）、HashMismatch（内容校验失败）这类"重试一万次也不会成功"的错误
    /// 也会被反复重试（30s/60s/120s 退避），既拖时间又让运维在界面上看到"还在重试"而误以为可自愈。
    /// </summary>
    public static bool IsRetryableCode(ArchiveResultCode code) => Retryable.Contains(code);

    public TimeSpan GetDelay(int attempt)
    {
        // attempt 从 1 开始：BaseDelay * 2^(attempt-1)，封顶 MaxDelay
        var factor = Math.Pow(2, Math.Max(0, attempt - 1));
        var delayMs = BaseDelay.TotalMilliseconds * factor;
        if (delayMs > MaxDelay.TotalMilliseconds) delayMs = MaxDelay.TotalMilliseconds;
        return TimeSpan.FromMilliseconds(delayMs);
    }

    /// <summary>
    /// 执行带重试的操作。每次返回 JobOutcome，成功或不可重试错误立即返回。
    /// </summary>
    public async Task<JobOutcome> ExecuteAsync(
        Func<int, CancellationToken, Task<JobOutcome>> action,
        Func<TimeSpan, CancellationToken, Task>? delayFunc = null,
        CancellationToken ct = default)
    {
        delayFunc ??= (d, c) => Task.Delay(d, c);
        JobOutcome outcome = JobOutcome.Fail(ArchiveResultCode.Unknown, "未执行", ArchiveItemStatus.ArchiveFailed);

        for (var attempt = 1; attempt <= MaxRetries + 1; attempt++)
        {
            outcome = await action(attempt, ct).ConfigureAwait(false);
            if (outcome.Success || !IsRetryable(outcome.Code) || attempt > MaxRetries)
                return outcome;

            await delayFunc(GetDelay(attempt), ct).ConfigureAwait(false);
        }

        return outcome;
    }
}
