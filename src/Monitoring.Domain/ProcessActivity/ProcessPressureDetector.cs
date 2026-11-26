namespace Monitoring.Domain.ProcessActivity;

public readonly record struct ProcessIdentity(int ProcessId, long StartUtcTicks);

public sealed record ProcessResourceSample(
    ProcessIdentity Identity, string ProcessName, DateTime CollectedUtc,
    double MonotonicSeconds, double IntervalSeconds, double? CpuPercent,
    long PrivateBytes, long WorkingSetBytes);

public sealed record ProcessPressureCandidate(
    ProcessIdentity Identity, string Mode, double CpuPercent, long PrivateBytes,
    long MemoryGrowthBytes, double GrowthBytesPerSecond, DateTime ObservedUtc);

public sealed class ProcessPressureOptions
{
    public double CpuThresholdPercent { get; init; } = 20;
    public double CpuSustainSeconds { get; init; } = 30;
    public double MemoryWindowSeconds { get; init; } = 180;
    public long MinimumMemoryGrowthBytes { get; init; } = 256L * 1024 * 1024;
    public double MinimumMemoryGrowthRatio { get; init; } = 0.1;
    public int MaximumTrackedProcesses { get; init; } = 4096;
}

/// <summary>
/// Detects sustained activity worth sampling. It never creates alerts.
/// State is scoped to one host and keyed by PID + creation time, never by process name or PID alone.
/// </summary>
public sealed class ProcessPressureDetector
{
    private const double MaximumSampleGapSeconds = 15;
    private readonly ProcessPressureOptions _options;
    private readonly Dictionary<ProcessIdentity, Trend> _trends = new();
    public bool CoverageLimited { get; private set; }
    public int TrackedCount => _trends.Count;

    public ProcessPressureDetector(ProcessPressureOptions? options = null)
    {
        _options = options ?? new();
        if (!double.IsFinite(_options.CpuThresholdPercent) || !double.IsFinite(_options.CpuSustainSeconds) ||
            !double.IsFinite(_options.MemoryWindowSeconds) || !double.IsFinite(_options.MinimumMemoryGrowthRatio) ||
            _options.CpuThresholdPercent is <= 0 or > 100 ||
            _options.CpuSustainSeconds < 10 || _options.MemoryWindowSeconds is < 30 or > 300 ||
            _options.MinimumMemoryGrowthBytes <= 0 || _options.MinimumMemoryGrowthRatio <= 0 ||
            _options.MaximumTrackedProcesses is < 1 or > 4096)
            throw new ArgumentOutOfRangeException(nameof(options));
    }

    public ProcessPressureCandidate? Observe(ProcessResourceSample sample)
    {
        if (sample.Identity.ProcessId <= 4 || sample.Identity.StartUtcTicks <= 0 ||
            !double.IsFinite(sample.MonotonicSeconds) || sample.PrivateBytes < 0) return null;
        if (!_trends.TryGetValue(sample.Identity, out var trend))
        {
            if (_trends.Count >= _options.MaximumTrackedProcesses) { CoverageLimited = true; return null; }
            _trends[sample.Identity] = trend = new();
        }
        var gap = trend.LastTime.HasValue ? sample.MonotonicSeconds - trend.LastTime.Value : sample.IntervalSeconds;
        if (gap <= 0 || gap > MaximumSampleGapSeconds || sample.IntervalSeconds is <= 0 or > MaximumSampleGapSeconds ||
            !double.IsFinite(sample.IntervalSeconds))
        {
            trend.HighCpuSeconds = 0;
            trend.Memory.Clear();
            trend.LastTime = sample.MonotonicSeconds;
            return null;
        }
        trend.LastTime = sample.MonotonicSeconds;
        var validCpu = sample.CpuPercent is >= 0 and <= 100;
        trend.HighCpuSeconds = validCpu && sample.CpuPercent >= _options.CpuThresholdPercent
            ? Math.Min(_options.CpuSustainSeconds, trend.HighCpuSeconds + Math.Min(gap, sample.IntervalSeconds))
            : 0;

        trend.Memory.Enqueue((sample.MonotonicSeconds, sample.PrivateBytes));
        while (trend.Memory.Count > 128 ||
               trend.Memory.Count > 1 && sample.MonotonicSeconds - trend.Memory.Peek().Time > _options.MemoryWindowSeconds + 5)
            trend.Memory.Dequeue();
        var first = trend.Memory.Peek();
        var growth = sample.PrivateBytes - first.Bytes;
        var span = sample.MonotonicSeconds - first.Time;
        var slope = 0.0;
        var growsAcrossWindow = false;
        // Short supported windows cannot accumulate twelve samples before older samples expire.
        // Keep the full time window and three-band growth checks, and scale only the sample floor
        // to the longest interval that does not reset the trend. Default 180-second windows retain twelve.
        var requiredSamples = Math.Min(12, (int)Math.Ceiling(_options.MemoryWindowSeconds / MaximumSampleGapSeconds) + 1);
        var enoughHistory = span >= _options.MemoryWindowSeconds * 0.95 && trend.Memory.Count >= requiredSamples;
        if (enoughHistory)
        {
            // Regression tolerates natural GC sawtooth; subtract origin to keep the arithmetic well scaled.
            var avgTime = trend.Memory.Average(p => p.Time - first.Time);
            var avgBytes = trend.Memory.Average(p => (double)p.Bytes - first.Bytes);
            double numerator = 0, denominator = 0;
            foreach (var p in trend.Memory)
            {
                var t = p.Time - first.Time - avgTime;
                numerator += t * (p.Bytes - first.Bytes - avgBytes);
                denominator += t * t;
            }
            slope = denominator > 0 ? numerator / denominator : 0;
            var bands = trend.Memory.GroupBy(p => Math.Min(2, (int)((p.Time - first.Time) / (span / 3))))
                .OrderBy(g => g.Key).Select(g =>
                {
                    var values = g.Select(x => x.Bytes).OrderBy(x => x).ToArray();
                    return values[values.Length / 2];
                }).ToArray();
            var minimumBandGrowth = _options.MinimumMemoryGrowthBytes / 10.0;
            growsAcrossWindow = bands.Length == 3 && bands[1] - bands[0] >= minimumBandGrowth &&
                                bands[2] - bands[1] >= minimumBandGrowth;
        }
        var cpu = trend.HighCpuSeconds >= _options.CpuSustainSeconds;
        var memory = enoughHistory && growsAcrossWindow && slope > 0 &&
                     growth >= _options.MinimumMemoryGrowthBytes &&
                     growth >= first.Bytes * _options.MinimumMemoryGrowthRatio;
        if (!cpu && !memory) return null;
        return new(sample.Identity, cpu && memory ? "Auto" : cpu ? "Cpu" : "Memory",
            sample.CpuPercent ?? 0, sample.PrivateBytes, growth, slope, sample.CollectedUtc);
    }

    public void RetainOnly(IReadOnlySet<ProcessIdentity> currentIdentities)
    {
        foreach (var identity in _trends.Keys.Where(x => !currentIdentities.Contains(x)).ToArray())
            _trends.Remove(identity);
        CoverageLimited = false;
    }

    private sealed class Trend
    {
        internal double? LastTime;
        internal double HighCpuSeconds;
        internal Queue<(double Time, long Bytes)> Memory { get; } = new();
    }
}
