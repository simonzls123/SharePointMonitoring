using Monitoring.Agent.Runtime;
using Monitoring.Agent.ProcessActivity;

namespace Monitoring.Api.Tests;

public class ProcessActivityResourceTests
{
    [Theory]
    [InlineData(0u, 0u, 2)]
    [InlineData(5u, 1000u, 20)]
    [InlineData(5u, 100u, 100)]
    [InlineData(5u, 3300u, 6)]
    [InlineData(5u, 10000u, 2)]
    public void NestedJobBudgetNeverExceedsHostCeiling(uint flags, uint parent, int expected)
    {
        var relative = WindowsJobObjectResourceLimiter.RelativeCpuPercentForHostCeiling(2, flags, parent);
        Assert.Equal(expected, relative);
        if (parent > 0) Assert.True(relative * parent / 10000.0 <= 2);
    }
    [Fact]
    public void ProcessSamplerFirstSampleDoesNotInventLifetimeCpu()
    {
        if (!OperatingSystem.IsWindows()) return;
        var sampler = new ProcessSampler(new());
        var first = sampler.Collect("Test");
        Assert.NotEmpty(first.Snapshot.Items);
        Assert.All(first.Snapshot.Items, row => { Assert.Null(row.CpuPercent); Assert.True(row.StartUtcTicks > 0); Assert.NotEqual(Environment.ProcessId, row.ProcessId); });
        Assert.Empty(first.Candidates);
        Assert.InRange(first.Snapshot.Items.Count, 1, 128);
    }

    [Fact]
    public void LargeResidentMappingRemainsVisibleEvenWithLittlePrivateMemoryAndNoCpuActivity()
    {
        var rows = Enumerable.Range(100, 30).Select(pid => new ProcessActivityRow(
            pid, pid, "busy-small", 2, 128L * 1024 * 1024, 128L * 1024 * 1024,
            1024, 0, 0, null)).ToList();
        // A file-backed/shared mapping can occupy substantial physical RAM while private bytes stay low.
        var mapped = new ProcessActivityRow(9999, 9999, "mapped-cache", 0,
            1024 * 1024, 4L * 1024 * 1024 * 1024, 0, 0, 0, null);
        rows.Add(mapped);
        Assert.Contains(mapped, ProcessSampler.RankVisibleRows(rows));
    }
}
