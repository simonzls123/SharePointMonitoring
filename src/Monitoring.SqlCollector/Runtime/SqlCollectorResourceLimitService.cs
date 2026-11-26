using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Monitoring.SqlCollector.Config;

namespace Monitoring.SqlCollector.Runtime;

/// <summary>
/// 在采集服务启动前应用资源硬限制（Job Object），并持有到进程结束（总 PRD v2 AC-13：
/// Agent 与 SqlCollector 均受 3 GiB/10% 硬限制）。HostedService 按注册顺序启动，必须先于 SqlCollectorService 注册。
/// </summary>
internal sealed class SqlCollectorResourceLimitService : IHostedService, IDisposable
{
    private readonly SqlCollectorOptions _options;
    private readonly ILogger<SqlCollectorResourceLimitService> _logger;
    private WindowsJobObjectResourceLimiter? _limiter;

    public SqlCollectorResourceLimitService(SqlCollectorOptions options, ILogger<SqlCollectorResourceLimitService> logger)
    {
        _options = options;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        var limits = _options.ResourceLimits;
        if (!limits.Enabled)
        {
            _logger.LogWarning("SqlCollector 资源硬限制已禁用（ResourceLimits.Enabled=false）");
            return Task.CompletedTask;
        }
        limits.Validate();
        _limiter = WindowsJobObjectResourceLimiter.Apply(limits.MemoryHardLimitMb, limits.CpuHardLimitPercent);
        _logger.LogInformation("SqlCollector 资源硬限制已生效：内存 {Memory} MiB / CPU {Cpu}%",
            limits.MemoryHardLimitMb, limits.CpuHardLimitPercent);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public void Dispose() => _limiter?.Dispose();
}
