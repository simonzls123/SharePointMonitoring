using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using Monitoring.Agent.Runtime;

// Acceptance fixture only: no network, files containing business data, or production process attachment.
// Retains at most 300 MiB, private bytes limited by a 512 MiB Job, host CPU capped at 1%, lifetime <=240s.
if (!OperatingSystem.IsWindows() || args.Length != 2 || !int.TryParse(args[0], out var seconds) ||
    seconds is < 5 or > 240 || !Path.IsPathFullyQualified(args[1])) return 2;
using var budget = WindowsJobObjectResourceLimiter.Apply(512,
    WindowsJobObjectResourceLimiter.GetRelativeCpuPercentForHostCeiling(1));
using var self = Process.GetCurrentProcess();
self.PriorityClass = ProcessPriorityClass.BelowNormal;
var identity = new { processId = self.Id, startUtcTicks = self.StartTime.ToUniversalTime().Ticks.ToString() };
File.WriteAllText(args[1] + ".started.json", JsonSerializer.Serialize(identity));
var elapsed = Stopwatch.StartNew();
var reason = "Completed";
long peakPrivate = 0;
try
{
    while (elapsed.Elapsed.TotalSeconds < seconds)
    {
        var pressure = Pressure.Check();
        if (pressure != null) { reason = pressure; break; }
        self.Refresh();
        peakPrivate = Math.Max(peakPrivate, self.PrivateMemorySize64);
        if (self.PrivateMemorySize64 >= 480L * 1024 * 1024) { reason = "TargetMemoryBudget"; break; }
        GrowingJob.RetainGrowingReportBuffer();
        Thread.Sleep(500);
    }
}
catch (OutOfMemoryException) { reason = "TargetMemoryBudget"; }
File.WriteAllText(args[1], JsonSerializer.Serialize(new
{
    identity.processId, identity.startUtcTicks, reason, elapsedSeconds = elapsed.Elapsed.TotalSeconds,
    peakPrivateBytes = peakPrivate, targetCpuMilliseconds = self.TotalProcessorTime.TotalMilliseconds,
    hostCpuCeilingPercent = 1, hardMemoryLimitMiB = 512, retainedLimitMiB = 300
}));
return reason == "Completed" ? 0 : 3;

internal static class GrowingJob
{
    private static readonly byte[][] Retained = new byte[300][];
    private static int _index;
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void RetainGrowingReportBuffer()
    {
        var buffer = new byte[1024 * 1024];
        buffer[0] = 1;
        Retained[_index++ % Retained.Length] = buffer;
    }
}

internal static class Pressure
{
    private static ulong _idle, _total;
    internal static string? Check()
    {
        var memory = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        if (!GlobalMemoryStatusEx(ref memory) || !GetSystemTimes(out var idle, out var kernel, out var user)) return "HostCountersUnavailable";
        if (memory.Load >= 60 || memory.AvailablePhysical < 3UL * 1024 * 1024 * 1024) return "HostMemoryPressure";
        var total = kernel + user;
        var busy = _total > 0 && total > _total ? 100.0 * (1 - (double)(idle - _idle) / (total - _total)) : 0;
        _idle = idle; _total = total;
        return busy >= 50 ? "HostCpuPressure" : null;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length, Load;
        public ulong TotalPhysical, AvailablePhysical, TotalPage, AvailablePage, TotalVirtual, AvailableVirtual, Extended;
    }
    [DllImport("kernel32.dll")] private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
    [DllImport("kernel32.dll")] private static extern bool GetSystemTimes(out ulong idle, out ulong kernel, out ulong user);
}
