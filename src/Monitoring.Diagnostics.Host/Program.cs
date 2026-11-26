using System.Diagnostics;
using System.Text.Json;
using Monitoring.Agent.Runtime;
using Monitoring.Diagnostics;

// Internal helper protocol. Not installed as a service; agent coordinator will supervise its lifetime.
if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
    throw new PlatformNotSupportedException("Windows x64 required");
if (args is ["cleanup"])
{
    using var gate = new Mutex(false, @"Global\SharePointMonitoring.ProcessActivity");
    var owns = false;
    try { owns = gate.WaitOne(0); }
    catch (AbandonedMutexException) { owns = true; }
    if (!owns) return 3; // A live owner still controls these sessions.
    try { TraceSession.CleanupOrphans(); return 0; }
    finally { gate.ReleaseMutex(); }
}
if (args.Length is not (5 or 7) || !int.TryParse(args[0], out var pid) || pid <= 4
    || !long.TryParse(args[1], out var startTicks)
    || !int.TryParse(args[2], out var seconds) || seconds is < 5 or > 30
    || args[3] is not ("Cpu" or "Memory" or "Auto") || !Path.IsPathFullyQualified(args[4]))
{
    Console.Error.WriteLine("Usage: Monitoring.Diagnostics.Host <pid> <startUtcTicks> <seconds:5..30> <Cpu|Memory|Auto> <absolute-result.json>");
    return 2;
}
var output = args[4];
var startedUtc = DateTime.UtcNow;
object result;
var exitCode = 0;
try
{
    using var parent = args.Length == 7 ? Process.GetProcessById(int.Parse(args[5])) : null;
    if (parent != null && parent.StartTime.ToUniversalTime().Ticks != long.Parse(args[6]))
        throw new InvalidOperationException("Supervisor identity changed");
    using var mutex = new Mutex(false, @"Global\SharePointMonitoring.ProcessActivity");
    var acquired = false;
    try { acquired = mutex.WaitOne(0); }
    catch (AbandonedMutexException) { acquired = true; }
    if (!acquired) throw new InvalidOperationException("Another process diagnostic is active");
    try
    {
        var relativeCpuLimit = WindowsJobObjectResourceLimiter.GetRelativeCpuPercentForHostCeiling(2);
        using var limits = WindowsJobObjectResourceLimiter.Apply(256, relativeCpuLimit);
        using var self = Process.GetCurrentProcess();
        self.PriorityClass = ProcessPriorityClass.BelowNormal;
        using var target = Process.GetProcessById(pid);
        if (target.StartTime.ToUniversalTime().Ticks != startTicks)
            throw new InvalidOperationException("Target process identity changed");
        HostPressureGuard.RequireNative64Bit(target);
        var hostPressure = new HostPressureGuard();
        var initialPressure = hostPressure.Check();
        if (initialPressure != null) throw new InvalidOperationException(initialPressure);
        NativeTrace.EnableProfilePrivilege();
        TraceSession.CleanupOrphans();
        var trace = new ActivityTrace(pid);
        var parser = trace.ConsumeAsync();
        TraceSession? kernel = null, clr = null;
        var stopReason = "Completed";
        try
        {
            clr = new TraceSession(false, trace.OnEvent);
            clr.EnableClr(pid, args[3] != "Cpu");
            trace.Begin();
            if (args[3] != "Memory") kernel = new TraceSession(true, trace.OnEvent);
            var until = Stopwatch.GetTimestamp() + seconds * Stopwatch.Frequency;
            while (Stopwatch.GetTimestamp() < until)
            {
                Thread.Sleep(250);
                self.Refresh();
                if (parent?.HasExited == true) { stopReason = "SupervisorExited"; break; }
                if (target.HasExited) { stopReason = "TargetExited"; break; }
                if (self.PrivateMemorySize64 > 192L * 1024 * 1024) { stopReason = "MemoryBudget"; break; }
                if (trace.Dropped > 0) { stopReason = "ConsumerBackpressure"; break; }
                var pressure = hostPressure.Check();
                if (pressure != null) { stopReason = pressure; break; }
            }
            trace.End();
            kernel?.Stop();
            clr.DisableRuntime();
            if (!target.HasExited && parent?.HasExited != true)
            {
                clr.EnableClr(pid, false, rundown: true);
                var deadline = Stopwatch.GetTimestamp() + 8 * Stopwatch.Frequency;
                while (!trace.RundownComplete && Stopwatch.GetTimestamp() < deadline && parent?.HasExited != true) Thread.Sleep(100);
            }
        }
        finally
        {
            try { kernel?.Stop(); }
            finally
            {
                clr?.Stop();
                trace.Complete();
                parser.GetAwaiter().GetResult();
                kernel?.Dispose();
                clr?.Dispose();
            }
        }
        self.Refresh();
        result = new
        {
            protocolVersion = 1, processId = pid, processStartUtcTicks = startTicks, startedUtc,
            completedUtc = DateTime.UtcNow, status = stopReason,
            kernelEventsLost = kernel?.EventsLost ?? 0, clrEventsLost = clr?.EventsLost ?? 0,
            realTimeBuffersLost = (kernel?.BuffersLost ?? 0) + (clr?.BuffersLost ?? 0),
            etwBufferBudgetBytes = (kernel?.BufferBytes ?? 0) + (clr?.BufferBytes ?? 0),
            helperCpuMilliseconds = self.TotalProcessorTime.TotalMilliseconds,
            helperHostCpuCeilingPercent = 2, helperRelativeJobCpuPercent = relativeCpuLimit,
            helperPeakWorkingSetBytes = self.PeakWorkingSet64, evidence = trace.Snapshot()
        };
    }
    finally { mutex.ReleaseMutex(); }
}
catch (Exception ex)
{
    result = new { protocolVersion = 1, processId = pid, processStartUtcTicks = startTicks,
        startedUtc, completedUtc = DateTime.UtcNow, status = "Unavailable", error = ex.Message };
    exitCode = 1;
}
var json = JsonSerializer.SerializeToUtf8Bytes(result, new JsonSerializerOptions { WriteIndented = false });
if (json.Length > 1024 * 1024) throw new InvalidOperationException("Result exceeds 1 MiB limit");
Directory.CreateDirectory(Path.GetDirectoryName(output)!);
var temp = output + "." + Environment.ProcessId + ".tmp";
File.WriteAllBytes(temp, json);
File.Move(temp, output, overwrite: true);
Console.WriteLine($"diagnostic-result bytes={json.Length} exitCode={exitCode}");
return exitCode;
