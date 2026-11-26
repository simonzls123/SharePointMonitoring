using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Monitoring.SqlCollector.Runtime;

/// <summary>
/// 把当前 SqlCollector 进程放入 Windows Job Object，并对整个 Job（Agent 及其子进程）施加
/// 已提交内存硬上限和整机 CPU 百分比硬上限。
/// </summary>
internal sealed class WindowsJobObjectResourceLimiter : IDisposable
{
    private const uint JobObjectLimitJobMemory = 0x00000200;
    private const uint CpuRateControlEnable = 0x1;
    private const uint CpuRateControlHardCap = 0x4;
    private const int JobObjectExtendedLimitInformationClass = 9;
    private const int JobObjectCpuRateControlInformationClass = 15;

    private readonly SafeFileHandle _job;

    private WindowsJobObjectResourceLimiter(SafeFileHandle job) => _job = job;

    public static WindowsJobObjectResourceLimiter Apply(int memoryLimitMb, int cpuLimitPercent)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Windows Job Object 仅支持 Windows");

        var job = CreateJobObject(IntPtr.Zero, null);
        if (job.IsInvalid)
            throw Win32("创建 Windows Job Object 失败");

        try
        {
            var memory = new JobObjectExtendedLimitInformation
            {
                BasicLimitInformation = new JobObjectBasicLimitInformation
                {
                    LimitFlags = JobObjectLimitJobMemory
                },
                JobMemoryLimit = new UIntPtr(ToMemoryLimitBytes(memoryLimitMb))
            };

            if (!SetInformationJobObject(
                    job,
                    JobObjectExtendedLimitInformationClass,
                    ref memory,
                    (uint)Marshal.SizeOf<JobObjectExtendedLimitInformation>()))
                throw Win32("设置 Agent 内存硬上限失败");

            var cpu = new JobObjectCpuRateControlInformation
            {
                ControlFlags = CpuRateControlEnable | CpuRateControlHardCap,
                CpuRate = ToCpuRate(cpuLimitPercent)
            };

            if (!SetInformationJobObject(
                    job,
                    JobObjectCpuRateControlInformationClass,
                    ref cpu,
                    (uint)Marshal.SizeOf<JobObjectCpuRateControlInformation>()))
                throw Win32("设置 Agent CPU 硬上限失败");

            if (!AssignProcessToJobObject(job, Process.GetCurrentProcess().Handle))
                throw Win32("把 Agent 进程加入 Windows Job Object 失败");

            return new WindowsJobObjectResourceLimiter(job);
        }
        catch
        {
            job.Dispose();
            throw;
        }
    }

    internal static uint ToCpuRate(int percent)
    {
        if (percent is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(percent));
        return checked((uint)percent * 100U);
    }

    internal static ulong ToMemoryLimitBytes(int memoryLimitMb)
    {
        if (memoryLimitMb < 1) throw new ArgumentOutOfRangeException(nameof(memoryLimitMb));
        return checked((ulong)memoryLimitMb * 1024UL * 1024UL);
    }

    private static Win32Exception Win32(string message)
        => new(Marshal.GetLastWin32Error(), message);

    public void Dispose() => _job.Dispose();

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectExtendedLimitInformation
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectCpuRateControlInformation
    {
        public uint ControlFlags;
        public uint CpuRate;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObject(IntPtr jobAttributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, IntPtr process);

    [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "SetInformationJobObject")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(
        SafeFileHandle job,
        int infoClass,
        ref JobObjectExtendedLimitInformation info,
        uint infoLength);

    [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "SetInformationJobObject")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(
        SafeFileHandle job,
        int infoClass,
        ref JobObjectCpuRateControlInformation info,
        uint infoLength);
}
