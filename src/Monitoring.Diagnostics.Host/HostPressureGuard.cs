using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Monitoring.Diagnostics;

internal sealed class HostPressureGuard
{
    private ulong _idle, _total;
    private long _busySince;
    internal string? Check()
    {
        var memory = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        if (!GlobalMemoryStatusEx(ref memory)) return "HostMemoryUnavailable";
        if (memory.TotalPhysical == 0 || memory.AvailablePhysical < memory.TotalPhysical / 10) return "HostMemoryPressure";
        if (!GetSystemTimes(out var idle, out var kernel, out var user)) return "HostCpuUnavailable";
        var total = kernel + user;
        if (_total != 0 && total > _total)
        {
            var busy = 100.0 * (1 - (double)(idle - _idle) / (total - _total));
            if (busy >= 95)
            {
                if (_busySince == 0) _busySince = Stopwatch.GetTimestamp();
                if (Stopwatch.GetElapsedTime(_busySince).TotalSeconds >= 3) return "HostCpuPressure";
            }
            else _busySince = 0;
        }
        _idle = idle; _total = total;
        return null;
    }

    internal static void RequireNative64Bit(Process process)
    {
        if (!IsWow64Process(process.Handle, out var wow64) || wow64)
            throw new InvalidOperationException("Only accessible x64 target processes are supported");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length, MemoryLoad;
        public ulong TotalPhysical, AvailablePhysical, TotalPageFile, AvailablePageFile,
            TotalVirtual, AvailableVirtual, AvailableExtendedVirtual;
    }
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out ulong idle, out ulong kernel, out ulong user);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool IsWow64Process(nint process, out bool wow64);
}
