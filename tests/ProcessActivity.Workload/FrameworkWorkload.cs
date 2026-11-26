// Compiled by the Windows .NET Framework csc.exe; no SDK or NuGet on the server.
using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;

internal static class FrameworkWorkload
{
    static void Main(string[] args)
    {
        var self = Process.GetCurrentProcess();
        Console.WriteLine("pid=" + self.Id + " startUtcTicks=" + self.StartTime.ToUniversalTime().Ticks);
        var watch = Stopwatch.StartNew();
        var duration = args.Length > 0 ? Math.Max(5, Math.Min(120, int.Parse(args[0]))) : 60;
        long iterations = 0;
        while (watch.Elapsed.TotalSeconds < duration)
        {
            DiagnosticWorkload.ExecuteCpuJob();
            DiagnosticWorkload.ExecuteAllocationJob();
            Thread.Sleep(5);
            iterations++;
        }
        self.Refresh();
        Console.WriteLine(string.Format(System.Globalization.CultureInfo.InvariantCulture,
            "{{\"iterations\":{0},\"elapsedSeconds\":{1},\"cpuMilliseconds\":{2},\"peakWorkingSetBytes\":{3}}}",
            iterations, watch.Elapsed.TotalSeconds, self.TotalProcessorTime.TotalMilliseconds, self.PeakWorkingSet64));
    }
}
internal static class DiagnosticWorkload
{
    private static double sink;
    private static readonly byte[][] retained = new byte[32][];
    private static int index;
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void ExecuteCpuJob() { CalculateInvoiceTotals(); }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CalculateInvoiceTotals()
    {
        var value = sink;
        for (var i = 1; i < 200000; i++) value += Math.Sqrt(i);
        sink = value;
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void ExecuteAllocationJob() { BuildReportBuffer(); }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void BuildReportBuffer()
    {
        var buffer = new byte[1024 * 1024];
        buffer[0] = 1;
        retained[index++ % retained.Length] = buffer;
    }
}
