using Monitoring.Domain.ProcessActivity;

namespace Monitoring.Agent.ProcessActivity;

public sealed class ProcessActivityOptions
{
    // Local deployment guard: remote module controls cannot grant profiling permissions.
    public bool AllowCapture { get; set; }
    public int SampleSeconds { get; set; } = 5;
    public int CaptureSeconds { get; set; } = 20;
    public int CooldownMinutes { get; set; } = 10;
    public int MaximumAutomaticPerHour { get; set; } = 4;
    public int MaximumCaptureSecondsPerHour { get; set; } = 120;
    public double CpuThresholdPercent { get; set; } = 20;
    public int CpuSustainSeconds { get; set; } = 30;
    public int MemoryGrowthWindowSeconds { get; set; } = 180;
    public int MemoryGrowthMiB { get; set; } = 256;
    public double MemoryGrowthRatio { get; set; } = 0.1;

    public void Validate()
    {
        if (SampleSeconds is < 5 or > 10 || CaptureSeconds is < 5 or > 30 ||
            CooldownMinutes is < 1 or > 1440 || MaximumAutomaticPerHour is < 1 or > 12 ||
            MaximumCaptureSecondsPerHour is < 5 or > 120)
            throw new InvalidOperationException("Invalid process activity resource budget");
        _ = new ProcessPressureDetector(ToPressureOptions());
    }
    internal ProcessPressureOptions ToPressureOptions() => new()
    {
        CpuThresholdPercent = CpuThresholdPercent, CpuSustainSeconds = CpuSustainSeconds,
        MemoryWindowSeconds = MemoryGrowthWindowSeconds, MinimumMemoryGrowthBytes = MemoryGrowthMiB * 1024L * 1024,
        MinimumMemoryGrowthRatio = MemoryGrowthRatio
    };
}
