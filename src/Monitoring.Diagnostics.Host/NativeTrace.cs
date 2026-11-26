using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Monitoring.Diagnostics;

// Windows SDK evntrace.h / evntcons.h. This executable is deliberately x64-only.
internal static class NativeTrace
{
    internal static readonly Guid RuntimeProvider = new("e13c0d23-ccbc-4e12-931b-d9cc2eee27e4");
    internal static readonly Guid RundownProvider = new("a669021c-c450-4609-a035-5af59af4df18");
    internal static readonly Guid StackProvider = new("def2fe46-7bd6-4b80-bd94-f57fe20d0ce3");
    internal static readonly Guid PerfInfoProvider = new("ce1dbfb4-137e-4da6-87b0-3f59aa102cbc");
    internal static readonly Guid KernelSessionId = new("a2b3b3d3-bc6a-4c12-8787-efb4e0d6d176");
    internal static readonly Guid ClrSessionId = new("b839142c-887c-4589-99fe-af01c1db7bde");
    internal const string KernelName = "SharePointMonitoring.ProcessActivity.Kernel";
    internal const string ClrName = "SharePointMonitoring.ProcessActivity.Clr";

    [StructLayout(LayoutKind.Explicit, Size = 120)]
    internal struct Properties
    {
        [FieldOffset(0)] public uint TotalSize;
        [FieldOffset(24)] public Guid SessionId;
        [FieldOffset(40)] public uint Clock;
        [FieldOffset(44)] public uint Flags;
        [FieldOffset(48)] public uint BufferSize;
        [FieldOffset(52)] public uint MinimumBuffers;
        [FieldOffset(56)] public uint MaximumBuffers;
        [FieldOffset(64)] public uint LogMode;
        [FieldOffset(68)] public uint FlushTimer;
        [FieldOffset(72)] public uint EnableFlags;
        [FieldOffset(80)] public uint NumberOfBuffers;
        [FieldOffset(88)] public uint EventsLost;
        [FieldOffset(100)] public uint RealTimeBuffersLost;
        [FieldOffset(116)] public uint LoggerNameOffset;
    }

    [StructLayout(LayoutKind.Explicit, Size = 448)]
    internal struct LogFile
    {
        [FieldOffset(8)] public nint LoggerName;
        [FieldOffset(28)] public uint Mode;
        [FieldOffset(424)] public nint Callback;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct EventDescriptor
    {
        public ushort Id;
        public byte Version, Channel, Level, Opcode;
        public ushort Task;
        public ulong Keyword;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Header
    {
        public ushort Size, HeaderType, Flags, Property;
        public uint ThreadId, ProcessId;
        public long Timestamp;
        public Guid Provider;
        public EventDescriptor Descriptor;
        public ulong ProcessorTime;
        public Guid ActivityId;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Record
    {
        public Header Header;
        public uint BufferContext;
        public ushort ExtendedDataCount, UserDataLength;
        public nint ExtendedData, UserData, UserContext;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ExtendedData
    {
        public ushort Reserved, Type, Linkage, Size;
        public ulong Pointer;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct EnableParameters
    {
        public uint Version, EnableProperty, ControlFlags;
        public Guid Source;
        public nint Filters;
        public uint FilterCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct FilterDescriptor { public ulong Pointer; public uint Size, Type; }

    [StructLayout(LayoutKind.Sequential, Size = 24)]
    internal struct ClassicEventId { public Guid Guid; public byte Type; }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    internal delegate void EventCallback(ref Record record);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    internal static extern uint StartTraceW(out ulong handle, string name, nint properties);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    internal static extern uint ControlTraceW(ulong handle, string name, nint properties, uint code);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern ulong OpenTraceW(ref LogFile logFile);
    [DllImport("advapi32.dll")]
    internal static extern uint ProcessTrace([In] ulong[] handles, uint count, nint start, nint end);
    [DllImport("advapi32.dll")]
    internal static extern uint CloseTrace(ulong handle);
    [DllImport("advapi32.dll")]
    internal static extern uint TraceSetInformation(ulong handle, int infoClass, ref ClassicEventId ids, uint size);
    [DllImport("advapi32.dll")]
    internal static extern uint EnableTraceEx2(ulong handle, ref Guid provider, uint code, byte level,
        ulong any, ulong all, uint timeout, ref EnableParameters parameters);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(nint process, uint access, out nint token);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool LookupPrivilegeValueW(string? system, string name, out long luid);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(nint token, bool disableAll, ref TokenPrivileges state,
        uint length, nint previous, nint returnLength);
    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(nint handle);
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct TokenPrivileges { public uint Count; public long Luid; public uint Attributes; }

    internal static void EnableProfilePrivilege()
    {
        if (!OpenProcessToken(new nint(-1), 0x20 | 0x8, out var token))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "OpenProcessToken");
        try
        {
            if (!LookupPrivilegeValueW(null, "SeSystemProfilePrivilege", out var luid))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "SeSystemProfilePrivilege");
            var p = new TokenPrivileges { Count = 1, Luid = luid, Attributes = 2 };
            if (!AdjustTokenPrivileges(token, false, ref p, 0, 0, 0) || Marshal.GetLastWin32Error() != 0)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "SeSystemProfilePrivilege unavailable");
        }
        finally { CloseHandle(token); }
    }

    internal static void Check(uint result, string operation)
    {
        if (result != 0) throw new Win32Exception((int)result, operation);
    }
}
