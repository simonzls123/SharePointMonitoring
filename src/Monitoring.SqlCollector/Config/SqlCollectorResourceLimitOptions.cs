namespace Monitoring.SqlCollector.Config;

/// <summary>SqlCollector 资源硬限制（总 PRD v2 AC-13）：Job Object 对进程及子进程施加整机 CPU 与已提交内存上限。</summary>
public sealed class SqlCollectorResourceLimitOptions
{
    /// <summary>是否启用操作系统级硬限制。</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>整台服务器 CPU 硬上限百分比（非单核）。默认 10%。</summary>
    public int CpuHardLimitPercent { get; set; } = 10;

    /// <summary>Job 内全部进程合计已提交内存硬上限（MiB）。默认 3072 = 3 GiB。</summary>
    public int MemoryHardLimitMb { get; set; } = 3072;

    public void Validate()
    {
        if (CpuHardLimitPercent is < 1 or > 100)
            throw new InvalidOperationException("SqlCollector:ResourceLimits:CpuHardLimitPercent 必须在 1-100 之间");
        if (MemoryHardLimitMb < 512)
            throw new InvalidOperationException("SqlCollector:ResourceLimits:MemoryHardLimitMb 必须 ≥ 512 MiB");
    }
}
