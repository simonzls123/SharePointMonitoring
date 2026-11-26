namespace Monitoring.Domain.Collection;

/// <summary>单模块运行状态（心跳回报用，总 PRD v2 9.3）。</summary>
public sealed record ModuleRunState(
    AgentModuleRuntimeState State,
    int ConsecutiveFailures,
    DateTime? LastAttemptUtc,
    DateTime? LastSuccessUtc,
    DateTime? NextAttemptUtc,
    string? LastErrorCode);

/// <summary>
/// 每模块独立 Supervisor（总 PRD v2 第 8 章）：单模块未处理异常只影响该模块，
/// 指数退避重试（2^n × 30s 封顶 10 分钟 + 随机抖动）；权限不足 → PermissionDenied；
/// 恢复成功自动回 Running。仅身份冲突/资源硬限制由宿主进程处理（本组件不停止宿主）。
/// </summary>
public sealed class ModuleSupervisor
{
    private readonly object _lock = new();
    private readonly Dictionary<string, ModuleRunState> _states = new(StringComparer.OrdinalIgnoreCase);
    private readonly Random _jitter = new();

    public static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan BaseBackoff = TimeSpan.FromSeconds(30);

    /// <summary>
    /// 执行一个模块步骤并维护其状态机。模块未启用时返回 Disabled 且不执行 action。
    /// 异常分类：UnauthorizedAccessException/System.Security.SecurityException → PermissionDenied；
    /// 其余 → Failed（退避重试）；成功后回 Running。
    /// </summary>
    public AgentModuleRuntimeState Run(string moduleKey, bool enabled, Action action)
        => RunCore(moduleKey, enabled, () => { action(); return Task.CompletedTask; }).GetAwaiter().GetResult();

    /// <summary>异步版（Agent/SqlCollector 采集步骤均为 async）。</summary>
    public Task<AgentModuleRuntimeState> RunAsync(string moduleKey, bool enabled, Func<Task> action)
        => RunCore(moduleKey, enabled, action);

    private async Task<AgentModuleRuntimeState> RunCore(string moduleKey, bool enabled, Func<Task> action)
    {
        if (!enabled)
        {
            SetState(moduleKey, AgentModuleRuntimeState.Disabled, null);
            return AgentModuleRuntimeState.Disabled;
        }

        var state = GetState(moduleKey);
        var now = DateTime.UtcNow;
        if (state.NextAttemptUtc.HasValue && state.NextAttemptUtc.Value > now && state.State != AgentModuleRuntimeState.Running)
        {
            // 退避中：跳过本轮（保持原状态，LastAttempt 不更新，避免心跳误报连续失败）
            return state.State;
        }

        SetState(moduleKey, AgentModuleRuntimeState.Starting, now);
        try
        {
            await action().ConfigureAwait(false);
            lock (_lock)
            {
                _states[moduleKey] = new ModuleRunState(
                    AgentModuleRuntimeState.Running, 0, now, now, null, null);
            }
            return AgentModuleRuntimeState.Running;
        }
        catch (OperationCanceledException) when (IsCancellationRequested)
        {
            // 宿主停止：不改变状态
            return state.State;
        }
        catch (UnauthorizedAccessException)
        {
            SetState(moduleKey, AgentModuleRuntimeState.PermissionDenied, now, "PermissionDenied");
            return AgentModuleRuntimeState.PermissionDenied;
        }
        catch (System.Security.SecurityException)
        {
            SetState(moduleKey, AgentModuleRuntimeState.PermissionDenied, now, "PermissionDenied");
            return AgentModuleRuntimeState.PermissionDenied;
        }
        catch (Exception ex)
        {
            var failures = state.ConsecutiveFailures + 1;
            var backoff = TimeSpan.FromSeconds(
                Math.Min(BaseBackoff.TotalSeconds * Math.Pow(2, Math.Min(failures, 6)), MaxBackoff.TotalSeconds));
            var next = DateTime.UtcNow.Add(backoff).AddMilliseconds(_jitter.Next(0, 5000));
            lock (_lock)
            {
                _states[moduleKey] = new ModuleRunState(
                    AgentModuleRuntimeState.Failed, failures, now, state.LastSuccessUtc, next,
                    TruncateError(ex));
            }
            return AgentModuleRuntimeState.Failed;
        }
    }

    private bool IsCancellationRequested { get; set; }

    /// <summary>宿主停止时调用：取消状态下不再推进退避。</summary>
    public void MarkCancellationRequested() => IsCancellationRequested = true;

    private ModuleRunState GetState(string moduleKey)
    {
        lock (_lock) return _states.TryGetValue(moduleKey, out var s) ? s : new ModuleRunState(AgentModuleRuntimeState.Disabled, 0, null, null, null, null);
    }

    private void SetState(string moduleKey, AgentModuleRuntimeState newState, DateTime? attemptUtc, string? errorCode = null)
    {
        lock (_lock)
        {
            var prev = _states.TryGetValue(moduleKey, out var s) ? s : null;
            _states[moduleKey] = new ModuleRunState(
                newState,
                prev?.ConsecutiveFailures ?? 0,
                attemptUtc ?? prev?.LastAttemptUtc,
                prev?.LastSuccessUtc,
                prev?.NextAttemptUtc,
                errorCode ?? prev?.LastErrorCode);
        }
    }

    private static string? TruncateError(Exception ex)
    {
        var message = ex.Message;
        return message?.Length > 300 ? message.Substring(0, 300) : message;
    }

    /// <summary>心跳回报快照（未跟踪的模块返回 null）。</summary>
    public ModuleRunState? Snapshot(string moduleKey)
    {
        lock (_lock) return _states.TryGetValue(moduleKey, out var s) ? s : null;
    }
}
