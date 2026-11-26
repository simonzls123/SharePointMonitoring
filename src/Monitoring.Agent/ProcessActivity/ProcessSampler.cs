using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using Monitoring.Domain.ProcessActivity;

namespace Monitoring.Agent.ProcessActivity;

internal sealed record ProcessActivityRow(int ProcessId,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString)] long StartUtcTicks, string Name,
    double? CpuPercent, long PrivateBytes, long WorkingSetBytes, long PrivateGrowthBytes,
    double? ReadBytesPerSecond, double? WriteBytesPerSecond, string? CandidateMode);
internal sealed record ProcessActivitySnapshot(DateTime ObservedUtc, long Sequence, string InstanceId,
    string State, int TotalProcesses, int InaccessibleProcesses, bool CoverageLimited,
    double CollectionMilliseconds, ulong PhysicalMemoryBytes, IReadOnlyList<ProcessActivityRow> Items);

/// <summary>Independent of IIS counters. No WMI, PowerShell, module enumeration or thread suspension.</summary>
internal sealed class ProcessSampler
{
    private readonly Dictionary<ProcessIdentity, Previous> _previous = new();
    private readonly ProcessPressureDetector _detector;
    private readonly string _instanceId = Guid.NewGuid().ToString("N");
    private long _sequence;
    private readonly uint _processors = GetActiveProcessorCount(0xffff);

    internal ProcessSampler(ProcessPressureOptions options) => _detector = new(options);

    internal (ProcessActivitySnapshot Snapshot, List<ProcessPressureCandidate> Candidates) Collect(string state)
    {
        if (_processors == 0) throw new InvalidOperationException("Host logical processor count unavailable");
        var timer = Stopwatch.StartNew();
        var utc = DateTime.UtcNow;
        var rows = new List<ProcessActivityRow>();
        var candidates = new List<ProcessPressureCandidate>();
        var seen = new HashSet<ProcessIdentity>();
        var denied = 0;
        var processes = Process.GetProcesses();
        foreach (var process in processes)
        {
            using (process)
            {
                if (process.Id <= 4 || process.Id == Environment.ProcessId) continue;
                if (seen.Count >= 4096) continue;
                try
                {
                    var identity = new ProcessIdentity(process.Id, process.StartTime.ToUniversalTime().Ticks);
                    var cpuSeconds = process.TotalProcessorTime.TotalSeconds;
                    var memory = process.PrivateMemorySize64;
                    var workingSet = process.WorkingSet64;
                    var time = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
                    // Process.Handle requests broad access; IO failure must not hide otherwise readable CPU/memory.
                    var ioHandle = OpenProcess(0x1000, false, process.Id);
                    var io = default(IoCounters);
                    bool ioValid;
                    try { ioValid = ioHandle != 0 && GetProcessIoCounters(ioHandle, out io); }
                    finally { if (ioHandle != 0) CloseHandle(ioHandle); }
                    _previous.TryGetValue(identity, out var old);
                    var elapsed = old == null ? 0 : time - old.Time;
                    double? cpu = old != null && elapsed > 0 && cpuSeconds >= old.CpuSeconds
                        ? Math.Clamp((cpuSeconds - old.CpuSeconds) / elapsed / _processors * 100, 0, 100) : null;
                    var candidate = _detector.Observe(new(identity, process.ProcessName, utc, time, elapsed,
                        cpu, memory, workingSet));
                    if (candidate != null) candidates.Add(candidate);
                    rows.Add(new(process.Id, identity.StartUtcTicks, process.ProcessName, cpu, memory, workingSet,
                        old == null ? 0 : memory - old.PrivateBytes,
                        ioValid && old?.IoValid == true && elapsed > 0 && io.ReadBytes >= old.ReadBytes
                            ? (io.ReadBytes - old.ReadBytes) / elapsed : null,
                        ioValid && old?.IoValid == true && elapsed > 0 && io.WriteBytes >= old.WriteBytes
                            ? (io.WriteBytes - old.WriteBytes) / elapsed : null, candidate?.Mode));
                    _previous[identity] = new(time, cpuSeconds, memory, ioValid, io.ReadBytes, io.WriteBytes);
                    seen.Add(identity);
                }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException)
                { denied++; }
            }
        }
        foreach (var id in _previous.Keys.Where(id => !seen.Contains(id)).ToArray()) _previous.Remove(id);
        _detector.RetainOnly(seen);
        // Detect before ranking: an idle large/growing process must not disappear behind CPU leaders.
        var selected = RankVisibleRows(rows);
        var memoryStatus = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        var totalMemory = GlobalMemoryStatusEx(ref memoryStatus) ? memoryStatus.TotalPhysical : 0;
        return (new(utc, ++_sequence, _instanceId, state, processes.Length, denied,
            seen.Count >= 4096 || selected.Length > 128, timer.Elapsed.TotalMilliseconds, totalMemory,
            selected.Take(128).ToArray()), candidates);
    }

    internal static ProcessActivityRow[] RankVisibleRows(IReadOnlyList<ProcessActivityRow> rows)
        => rows.OrderByDescending(x => x.CpuPercent ?? -1).Take(10)
            .Concat(rows.OrderByDescending(x => x.PrivateBytes).Take(10))
            .Concat(rows.OrderByDescending(x => x.WorkingSetBytes).Take(10))
            .Concat(rows.OrderByDescending(x => x.PrivateGrowthBytes).Take(10))
            .Concat(rows.Where(x => x.CandidateMode != null))
            .DistinctBy(x => new ProcessIdentity(x.ProcessId, x.StartUtcTicks)).ToArray();

    private sealed record Previous(double Time, double CpuSeconds, long PrivateBytes, bool IoValid, ulong ReadBytes, ulong WriteBytes);
    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters { public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes; }
    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length, Load;
        public ulong TotalPhysical, AvailablePhysical, TotalPage, AvailablePage, TotalVirtual, AvailableVirtual, Extended;
    }
    [DllImport("kernel32.dll")] private static extern uint GetActiveProcessorCount(ushort groupNumber);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern nint OpenProcess(uint access, bool inherit, int processId);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(nint handle);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetProcessIoCounters(nint process, out IoCounters counters);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
}
