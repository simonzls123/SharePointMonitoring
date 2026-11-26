using System.Runtime.InteropServices;
using static Monitoring.Diagnostics.NativeTrace;

namespace Monitoring.Diagnostics;

internal sealed class TraceSession : IDisposable
{
    // Caller must own the host-wide mutex. Never stop sessions with a foreign GUID.
    internal static void CleanupOrphans()
    {
        foreach (var (name, id) in new[] { (KernelName, KernelSessionId), (ClrName, ClrSessionId) })
        {
            var buffer = Marshal.AllocHGlobal(2048);
            try
            {
                unsafe { new Span<byte>((void*)buffer, 2048).Clear(); }
                Marshal.StructureToPtr(new Properties { TotalSize = 2048, LoggerNameOffset = 120 }, buffer, false);
                var query = ControlTraceW(0, name, buffer, 0);
                if (query == 4201) continue;
                Check(query, "Query orphan " + name);
                if (Marshal.PtrToStructure<Properties>(buffer).SessionId != id)
                    throw new InvalidOperationException("Foreign ETW session uses reserved name: " + name);
                Check(ControlTraceW(0, name, buffer, 1), "Stop orphan " + name);
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
    }

    private readonly string _name;
    private readonly nint _properties;
    private readonly EventCallback _callback;
    private ulong _controller, _consumer = ulong.MaxValue;
    private Task<uint>? _pump;
    private bool _stopped;
    internal uint EventsLost { get; private set; }
    internal uint BuffersLost { get; private set; }
    internal uint BufferBytes { get; private set; }

    internal TraceSession(bool kernel, EventCallback callback)
    {
        _name = kernel ? KernelName : ClrName;
        _callback = callback;
        _properties = Marshal.AllocHGlobal(2048);
        unsafe { new Span<byte>((void*)_properties, 2048).Clear(); }
        var props = new Properties
        {
            TotalSize = 2048, SessionId = kernel ? KernelSessionId : ClrSessionId,
            Clock = 1, Flags = 0x20000, // WNODE_FLAG_TRACED_GUID, QPC timestamps
            BufferSize = 64, MinimumBuffers = 16, MaximumBuffers = 256,
            LogMode = 0x100 | (kernel ? 0x02000000u : 0), // REAL_TIME | SYSTEM_LOGGER
            FlushTimer = 1, EnableFlags = kernel ? 0x01000000u : 0, // PROFILE only
            LoggerNameOffset = 120
        };
        Marshal.StructureToPtr(props, _properties, false);
        try
        {
            // Existing named sessions are not stopped here. The coordinator owns orphan cleanup.
            Check(StartTraceW(out _controller, _name, _properties), "StartTrace " + _name);
            Check(ControlTraceW(_controller, _name, _properties, 0), "QueryTrace");
            var actual = Marshal.PtrToStructure<Properties>(_properties);
            BufferBytes = checked(actual.MaximumBuffers * actual.BufferSize * 1024);
            if (BufferBytes > 16 * 1024 * 1024)
                throw new InvalidOperationException("ETW buffer budget exceeded");
            if (kernel)
            {
                var stack = new ClassicEventId { Guid = PerfInfoProvider, Type = 46 }; // SampledProfile
                Check(TraceSetInformation(_controller, 3, ref stack, 24), "Enable profile stackwalk");
            }
            var name = Marshal.StringToHGlobalUni(_name);
            try
            {
                var log = new LogFile
                {
                    LoggerName = name, Mode = 0x10000110, // EVENT_RECORD | RAW_TIMESTAMP | REAL_TIME
                    Callback = Marshal.GetFunctionPointerForDelegate(_callback)
                };
                _consumer = OpenTraceW(ref log);
                if (_consumer == ulong.MaxValue)
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "OpenTrace");
                _pump = Task.Factory.StartNew(() => ProcessTrace([_consumer], 1, 0, 0),
                    CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            }
            finally { Marshal.FreeHGlobal(name); }
        }
        catch { Dispose(); throw; }
    }

    internal unsafe void EnableClr(int pid, bool memory, bool rundown = false)
    {
        uint processId = checked((uint)pid);
        var filter = new FilterDescriptor { Pointer = (ulong)&processId, Size = 4, Type = 0x80000004 };
        var p = new EnableParameters
        {
            Version = 2, EnableProperty = memory && !rundown ? 4u : 0u, // STACK_TRACE
            Filters = (nint)(&filter), FilterCount = 1
        };
        var provider = rundown ? RundownProvider : RuntimeProvider;
        // No NGen enumeration, heap dump, forced GC, exception flood or arbitrary provider arguments.
        var keywords = rundown ? 0x118ul : 0x18ul | (memory ? 1ul : 0ul);
        Check(EnableTraceEx2(_controller, ref provider, 1, 5, keywords, 0, 1000, ref p),
            rundown ? "Enable CLR rundown" : "Enable target CLR");
    }

    internal void DisableRuntime()
    {
        var provider = RuntimeProvider;
        var parameters = new EnableParameters { Version = 2 };
        Check(EnableTraceEx2(_controller, ref provider, 0, 0, 0, 0, 1000, ref parameters), "Disable target CLR");
    }

    internal void Stop()
    {
        if (_stopped) return;
        _stopped = true;
        if (_controller != 0)
        {
            var result = ControlTraceW(_controller, _name, _properties, 1);
            if (result != 0 && result != 4201) Check(result, "StopTrace " + _name);
            var p = Marshal.PtrToStructure<Properties>(_properties);
            EventsLost = p.EventsLost;
            BuffersLost = p.RealTimeBuffersLost;
            _controller = 0;
        }
        if (_pump != null && !_pump.Wait(TimeSpan.FromSeconds(3)))
        {
            CloseTrace(_consumer);
            _pump.Wait(TimeSpan.FromSeconds(2));
        }
        if (_pump is { IsCompletedSuccessfully: true })
            Check(_pump.Result, "ProcessTrace " + _name);
    }

    public void Dispose()
    {
        try { Stop(); }
        finally
        {
            if (_consumer != ulong.MaxValue) { CloseTrace(_consumer); _consumer = ulong.MaxValue; }
            // Callback must stay alive until ProcessTrace has returned.
            GC.KeepAlive(_callback);
            Marshal.FreeHGlobal(_properties);
        }
    }
}
