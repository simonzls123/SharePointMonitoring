using System.Diagnostics;
using System.Runtime.CompilerServices;

// Bounded synthetic target, never hosted in the business process.
// Two known call paths, <=32 MiB retained, at most one CPU core, exits by itself.
Console.WriteLine($"pid={Environment.ProcessId} startUtcTicks={Process.GetCurrentProcess().StartTime.ToUniversalTime().Ticks}");
var duration = args.Length > 0 ? Math.Clamp(int.Parse(args[0]), 5, 120) : 60;
var watch = Stopwatch.StartNew();
long iterations = 0;
while (watch.Elapsed.TotalSeconds < duration)
{
    DiagnosticWorkload.ExecuteCpuJob();
    DiagnosticWorkload.ExecuteAllocationJob();
    Thread.Sleep(5);
    iterations++;
}
Console.WriteLine($"workload-complete cpuMs={Process.GetCurrentProcess().TotalProcessorTime.TotalMilliseconds}");
Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new { iterations, elapsedSeconds = watch.Elapsed.TotalSeconds,
    cpuMilliseconds = Process.GetCurrentProcess().TotalProcessorTime.TotalMilliseconds,
    peakWorkingSetBytes = Process.GetCurrentProcess().PeakWorkingSet64 }));

internal static class DiagnosticWorkload
{
    private static double _sink;
    private static readonly byte[][] Retained = new byte[32][];
    private static int _index;
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void ExecuteCpuJob() => CalculateInvoiceTotals();
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CalculateInvoiceTotals()
    {
        var value = _sink;
        for (var i = 1; i < 200000; i++) value += Math.Sqrt(i);
        _sink = value;
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void ExecuteAllocationJob() => BuildReportBuffer();
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void BuildReportBuffer()
    {
        var buffer = new byte[1024 * 1024];
        buffer[0] = 1;
        Retained[_index++ % Retained.Length] = buffer;
    }
}
