using System.Diagnostics;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Monitoring.Agent.Config;

namespace Monitoring.Agent.Runtime;

/// <summary>在采集服务启动前应用资源硬限制，并在整个进程生命周期内持有 Job Object。</summary>
public interface IAgentResourceGovernor
{
    bool ShouldDeferNonCriticalCollection { get; }
    AgentResourceUsage CurrentUsage { get; }
}

public sealed record AgentResourceUsage(double CpuPercent, long PrivateMemoryMb, bool IsSoftLimited);

internal sealed class AgentResourceLimitService : IHostedService, IAgentResourceGovernor, IDisposable
{
    private readonly AgentResourceLimitOptions _options;
    private readonly ILogger<AgentResourceLimitService> _logger;
    private WindowsJobObjectResourceLimiter? _limiter;
    private CancellationTokenSource? _monitorStop;
    private Task? _monitorTask;
    private AgentResourceUsage _usage = new(0, 0, false);

    public bool ShouldDeferNonCriticalCollection => CurrentUsage.IsSoftLimited;
    public AgentResourceUsage CurrentUsage => Volatile.Read(ref _usage);

    public AgentResourceLimitService(AgentOptions options, ILogger<AgentResourceLimitService> logger)
    {
        _options = options.ResourceLimits;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _options.Validate();
        if (!_options.Enabled)
        {
            _logger.LogWarning("Agent 资源硬限制已关闭");
            return Task.CompletedTask;
        }

        if (!OperatingSystem.IsWindows())
        {
            _logger.LogInformation("当前不是 Windows，跳过 Windows Job Object 资源限制");
            return Task.CompletedTask;
        }

        try
        {
            _limiter = WindowsJobObjectResourceLimiter.Apply(
                _options.MemoryHardLimitMb,
                _options.CpuHardLimitPercent);

            _monitorStop = new CancellationTokenSource();
            _monitorTask = MonitorAsync(_monitorStop.Token);

            var cpuSoft = _options.CpuSoftLimitPercent > 0
                ? $"{_options.CpuSoftLimitPercent}%"
                : "关闭（由CPU硬上限直接节流）";
            _logger.LogInformation(
                "Agent 资源限制已生效：硬上限 Job内存={MemoryMiB} MiB/整机CPU={CpuPercent}%，内存回压阈值 PrivateMemory={MemorySoftMiB} MiB，CPU软阈值={CpuSoft}",
                _options.MemoryHardLimitMb,
                _options.CpuHardLimitPercent,
                _options.MemorySoftLimitMb,
                cpuSoft);
        }
        catch (Exception ex) when (!_options.FailStartupIfCannotApply)
        {
            _logger.LogCritical(
                ex,
                "Agent 资源硬限制应用失败，但配置允许继续启动；当前进程没有可靠的CPU/内存硬上限");
        }

        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_monitorStop == null || _monitorTask == null) return;
        _monitorStop.Cancel();
        try { await _monitorTask.WaitAsync(cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
    }

    private async Task MonitorAsync(CancellationToken ct)
    {
        using var process = Process.GetCurrentProcess();
        var previousCpu = process.TotalProcessorTime;
        var previousSample = DateTime.UtcNow;
        var previousLimited = false;

        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(_options.MonitorIntervalSeconds), ct).ConfigureAwait(false);
            process.Refresh();

            var now = DateTime.UtcNow;
            var cpu = CalculateCpuPercent(
                process.TotalProcessorTime - previousCpu,
                now - previousSample,
                Environment.ProcessorCount);
            var memoryMb = process.PrivateMemorySize64 / (1024 * 1024);
            var limited = (_options.CpuSoftLimitPercent > 0 && cpu >= _options.CpuSoftLimitPercent)
                          || memoryMb >= _options.MemorySoftLimitMb;

            Volatile.Write(ref _usage, new AgentResourceUsage(cpu, memoryMb, limited));
            previousCpu = process.TotalProcessorTime;
            previousSample = now;

            if (limited && !previousLimited)
            {
                _logger.LogWarning(
                    "Agent 达到资源回压阈值，日志读取与非关键状态采集将短暂等待：CPU={Cpu:F1}%（CPU软阈值{CpuSoft}），PrivateMemory={Memory} MiB/{MemorySoft} MiB",
                    cpu,
                    _options.CpuSoftLimitPercent > 0 ? $"={_options.CpuSoftLimitPercent}%" : "已关闭",
                    memoryMb,
                    _options.MemorySoftLimitMb);
            }
            else if (!limited && previousLimited)
            {
                _logger.LogInformation(
                    "Agent 资源已回落，恢复全部采集：CPU={Cpu:F1}%，PrivateMemory={Memory} MiB",
                    cpu, memoryMb);
            }

            previousLimited = limited;
        }
    }

    internal static double CalculateCpuPercent(TimeSpan cpuTime, TimeSpan elapsed, int processorCount)
    {
        if (elapsed <= TimeSpan.Zero || processorCount <= 0) return 0;
        return Math.Max(0, cpuTime.TotalMilliseconds / elapsed.TotalMilliseconds / processorCount * 100.0);
    }

    public void Dispose()
    {
        // 崩溃修复：Host 停止时本服务可能先于其它组件 Dispose，_monitorStop 可能已被外部释放，
        // 对已释放的 CTS 调 Cancel() 会抛 ObjectDisposedException 导致进程未处理异常崩溃。
        try { _monitorStop?.Cancel(); }
        catch (ObjectDisposedException) { }
        try { _monitorStop?.Dispose(); }
        catch (ObjectDisposedException) { }
        _limiter?.Dispose();
    }
}
