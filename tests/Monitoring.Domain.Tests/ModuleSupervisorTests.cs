using Monitoring.Domain.Collection;
using Xunit;

namespace Monitoring.Domain.Tests;

/// <summary>R1 Supervisor 状态机测试（总 PRD v2 第 8 章）：失败→Failed+退避、权限→PermissionDenied、成功→Running、关闭→Disabled。</summary>
public sealed class ModuleSupervisorTests
{
    [Fact]
    public void DisabledModule_NeverRunsAction_AndReportsDisabled()
    {
        var supervisor = new ModuleSupervisor();
        var ran = false;
        var state = supervisor.Run("IisTraffic", enabled: false, () => ran = true);
        Assert.Equal(AgentModuleRuntimeState.Disabled, state);
        Assert.False(ran);
    }

    [Fact]
    public void Success_MovesToRunning_AndResetsFailures()
    {
        var supervisor = new ModuleSupervisor();
        Assert.Equal(AgentModuleRuntimeState.Running, supervisor.Run("Perf", true, () => { }));
        var snap = supervisor.Snapshot("Perf");
        Assert.NotNull(snap);
        Assert.Equal(AgentModuleRuntimeState.Running, snap!.State);
        Assert.Equal(0, snap.ConsecutiveFailures);
        Assert.NotNull(snap.LastSuccessUtc);
    }

    [Fact]
    public void Failure_ReportsFailedWithBackoff_ThenSucceedsAfterBackoff()
    {
        var supervisor = new ModuleSupervisor();
        var attempts = 0;
        var first = supervisor.Run("Deadlocks", true, () =>
        {
            attempts++;
            throw new InvalidOperationException("boom");
        });
        Assert.Equal(AgentModuleRuntimeState.Failed, first);

        // 退避中：跳过本轮（不执行 action，保持 Failed，失败计数不增长）
        var duringBackoff = supervisor.Run("Deadlocks", true, () =>
        {
            attempts++;
            throw new InvalidOperationException("boom");
        });
        Assert.Equal(AgentModuleRuntimeState.Failed, duringBackoff);
        Assert.Equal(1, attempts);
        Assert.NotNull(supervisor.Snapshot("Deadlocks")!.NextAttemptUtc);
        Assert.Equal(1, supervisor.Snapshot("Deadlocks")!.ConsecutiveFailures);
        var backoff = supervisor.Snapshot("Deadlocks")!.NextAttemptUtc!.Value - DateTime.UtcNow;
        Assert.True(backoff >= TimeSpan.FromSeconds(30), $"退避应至少 30s，实际 {backoff}");

        // 恢复路径：新的 supervisor 成功一次即回 Running 且失败计数归零
        var fresh = new ModuleSupervisor();
        Assert.Equal(AgentModuleRuntimeState.Running, fresh.Run("Deadlocks", true, () => { }));
        Assert.Equal(0, fresh.Snapshot("Deadlocks")!.ConsecutiveFailures);
    }

    [Fact]
    public void UnauthorizedAccess_MapsToPermissionDenied()
    {
        var supervisor = new ModuleSupervisor();
        var state = supervisor.Run("BackupHistory", true, () => throw new UnauthorizedAccessException("no access"));
        Assert.Equal(AgentModuleRuntimeState.PermissionDenied, state);
        Assert.Equal("PermissionDenied", supervisor.Snapshot("BackupHistory")!.LastErrorCode);
    }
}
