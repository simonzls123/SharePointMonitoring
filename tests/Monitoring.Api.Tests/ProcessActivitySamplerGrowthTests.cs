using System.Diagnostics;
using Monitoring.Agent.ProcessActivity;
using Xunit.Abstractions;

namespace Monitoring.Api.Tests;

public sealed class ProcessActivitySamplerGrowthTests(ITestOutputHelper output)
{
    [Fact]
    public async Task RealWindowsSampler_DetectsBoundedTargetGrowthInShortWindow()
    {
        Assert.True(OperatingSystem.IsWindows());
        var directory = Path.Combine(Path.GetTempPath(), "spm-growth-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var script = Path.Combine(directory, "grow.ps1");
        var signal = Path.Combine(directory, "start");
        var ready = Path.Combine(directory, "ready");
        Process? target = null;
        try
        {
            // A separate owned target retains at most 128 MiB and exits after 90 seconds.
            // It neither loads the diagnostic helper nor attaches to any business process.
            await File.WriteAllTextAsync(script, """
                param([string]$Signal,[string]$Ready)
                $ErrorActionPreference='Stop'
                $clock=[Diagnostics.Stopwatch]::StartNew()
                $retained=New-Object 'System.Collections.Generic.List[byte[]]'
                [IO.File]::WriteAllText($Ready,'ready')
                while(-not [IO.File]::Exists($Signal) -and $clock.Elapsed.TotalSeconds -lt 20){Start-Sleep -Milliseconds 100}
                if(-not [IO.File]::Exists($Signal)){exit 2}
                for($i=0;$i -lt 16;$i++){
                    $buffer=New-Object byte[] (8*1024*1024)
                    $buffer[0]=1
                    $retained.Add($buffer)
                    Start-Sleep -Seconds 2
                }
                while($clock.Elapsed.TotalSeconds -lt 90){Start-Sleep -Milliseconds 250}
                [GC]::KeepAlive($retained)
                """);
            var start = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true };
            foreach (var value in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script, "-Signal", signal, "-Ready", ready })
                start.ArgumentList.Add(value);
            target = Process.Start(start)!;
            var deadline = Stopwatch.StartNew();
            while (!File.Exists(ready) && deadline.Elapsed < TimeSpan.FromSeconds(15))
            {
                Assert.False(target.HasExited, "Owned growth target exited during startup.");
                await Task.Delay(100);
            }
            Assert.True(File.Exists(ready), "Owned growth target was not ready.");
            var sampler = new ProcessSampler(new()
            {
                CpuThresholdPercent = 100, MemoryWindowSeconds = 30,
                MinimumMemoryGrowthBytes = 32L * 1024 * 1024, MinimumMemoryGrowthRatio = 0.05
            });
            sampler.Collect("Test");
            await File.WriteAllTextAsync(signal, "start");
            var growthTime = Stopwatch.StartNew();
            var found = false;
            while (growthTime.Elapsed < TimeSpan.FromSeconds(50))
            {
                await Task.Delay(TimeSpan.FromSeconds(5));
                Assert.False(target.HasExited, "Owned growth target exited before detection.");
                var collected = sampler.Collect("Test");
                var candidate = collected.Candidates.SingleOrDefault(x => x.Identity.ProcessId == target.Id);
                if (candidate == null) continue;
                Assert.Equal(target.StartTime.ToUniversalTime().Ticks, candidate.Identity.StartUtcTicks);
                Assert.Equal("Memory", candidate.Mode);
                Assert.True(growthTime.Elapsed.TotalSeconds >= 30, "Growth triggered before a full observation window.");
                Assert.Contains(collected.Snapshot.Items, x => x.ProcessId == target.Id && x.CandidateMode == "Memory");
                output.WriteLine($"Real process growth detected after {growthTime.Elapsed.TotalSeconds:F1}s; measured growth {candidate.MemoryGrowthBytes / 1048576.0:F1} MiB.");
                found = true;
                break;
            }
            Assert.True(found, "Sustained growth in the real Windows process did not become a diagnostic candidate.");
        }
        finally
        {
            try
            {
                if (target != null)
                {
                    if (!target.HasExited) { target.Kill(entireProcessTree: true); await target.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
                    target.Dispose();
                }
            }
            finally { Directory.Delete(directory, recursive: true); }
        }
    }
}
