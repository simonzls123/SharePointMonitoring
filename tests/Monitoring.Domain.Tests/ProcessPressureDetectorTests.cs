using Monitoring.Domain.ProcessActivity;

namespace Monitoring.Domain.Tests;

public sealed class ProcessPressureDetectorTests
{
    private const long MiB = 1024 * 1024;
    private static ProcessResourceSample Sample(int tick, double? cpu = 40, long memory = 1024 * MiB, long start = 1)
        => new(new(123, start), "job", DateTime.UnixEpoch.AddSeconds(tick * 5), tick * 5, 5, cpu, memory, memory);

    [Fact]
    public void RequiresSixValidHighIntervals()
    {
        var detector = new ProcessPressureDetector();
        Assert.Null(detector.Observe(Sample(0, null)));
        for (var t = 1; t < 6; t++) Assert.Null(detector.Observe(Sample(t)));
        Assert.Equal("Cpu", detector.Observe(Sample(6))?.Mode);
    }

    [Fact]
    public void ShortSpikeAndMissingMeasurementResetStreak()
    {
        var detector = new ProcessPressureDetector();
        for (var t = 0; t < 5; t++) Assert.Null(detector.Observe(Sample(t)));
        Assert.Null(detector.Observe(Sample(5, null)));
        Assert.Null(detector.Observe(Sample(6)));
        Assert.Null(detector.Observe(Sample(7, 0)));
    }

    [Fact]
    public void ReusedPidDoesNotInheritOldProcessHistory()
    {
        var detector = new ProcessPressureDetector();
        for (var t = 0; t < 5; t++) detector.Observe(Sample(t));
        Assert.Null(detector.Observe(Sample(5, start: 2)));
    }

    [Fact]
    public void LargeStableMemoryDoesNotRepeatedlyTrigger()
    {
        var detector = new ProcessPressureDetector();
        for (var t = 0; t < 150; t++)
            Assert.Null(detector.Observe(Sample(t, 2, 50_000 * MiB)));
    }

    [Fact]
    public void SustainedGrowthWithGcSawtoothTriggersAllocationSampling()
    {
        var detector = new ProcessPressureDetector();
        ProcessPressureCandidate? last = null;
        for (var t = 0; t <= 36; t++)
            last = detector.Observe(Sample(t, 2, (1024 + t * 10 + t % 4 * 10) * MiB));
        Assert.Equal("Memory", last?.Mode);
        Assert.True(last!.GrowthBytesPerSecond > 0);
    }

    [Theory]
    [InlineData(30, 5)]
    [InlineData(30, 10)]
    [InlineData(60, 5)]
    [InlineData(60, 10)]
    [InlineData(180, 5)]
    [InlineData(180, 10)]
    public void SupportedSamplingCadencesDetectGrowthAfterTheConfiguredWindow(int windowSeconds, int intervalSeconds)
    {
        var detector = new ProcessPressureDetector(new() { MemoryWindowSeconds = windowSeconds });
        ProcessPressureCandidate? candidate = null;
        for (var elapsed = 0; elapsed <= windowSeconds; elapsed += intervalSeconds)
        {
            var memory = 1024 * MiB + 512 * MiB * elapsed / windowSeconds;
            var sample = new ProcessResourceSample(new(123, 1), "job", DateTime.UnixEpoch.AddSeconds(elapsed),
                elapsed, intervalSeconds, 0, memory, memory);
            candidate = detector.Observe(sample);
            if (elapsed < windowSeconds * 0.95) Assert.Null(candidate);
        }
        Assert.Equal("Memory", candidate?.Mode);
    }

    [Theory]
    [InlineData(30, 5)]
    [InlineData(30, 10)]
    [InlineData(60, 10)]
    public void ShortWindowStillRejectsOneAllocationFollowedByPlateau(int windowSeconds, int intervalSeconds)
    {
        var detector = new ProcessPressureDetector(new() { MemoryWindowSeconds = windowSeconds });
        for (var elapsed = 0; elapsed <= windowSeconds * 3; elapsed += intervalSeconds)
        {
            var memory = (elapsed < windowSeconds / 2 ? 1024 : 2048) * MiB;
            var sample = new ProcessResourceSample(new(123, 1), "job", DateTime.UnixEpoch.AddSeconds(elapsed),
                elapsed, intervalSeconds, 0, memory, memory);
            Assert.Null(detector.Observe(sample));
        }
    }

    [Fact]
    public void TelemetryGapDoesNotCountAsSustainedPressure()
    {
        var detector = new ProcessPressureDetector();
        for (var t = 0; t < 5; t++) detector.Observe(Sample(t));
        Assert.Null(detector.Observe(Sample(100)));
        Assert.Null(detector.Observe(Sample(101)));
    }

    [Fact]
    public void OneLargeAllocationFollowedByPlateauIsNotSustainedGrowth()
    {
        var detector = new ProcessPressureDetector();
        for (var t = 0; t <= 72; t++)
            Assert.Null(detector.Observe(Sample(t, 2, (t < 12 ? 1024 : 2048) * MiB)));
    }

    [Fact]
    public void TrackingIsBoundedAndCoverageIsExplicit()
    {
        var detector = new ProcessPressureDetector(new() { MaximumTrackedProcesses = 1 });
        detector.Observe(Sample(0));
        Assert.Null(detector.Observe(Sample(1, start: 2)));
        Assert.True(detector.CoverageLimited);
        Assert.Equal(1, detector.TrackedCount);
        detector.RetainOnly(new HashSet<ProcessIdentity> { new(123, 2) });
        Assert.Equal(0, detector.TrackedCount);
        Assert.False(detector.CoverageLimited);
    }
}
