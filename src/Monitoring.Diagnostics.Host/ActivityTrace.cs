using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Channels;
using static Monitoring.Diagnostics.NativeTrace;

namespace Monitoring.Diagnostics;

internal sealed class ActivityTrace
{
    private readonly int _pid;
    private readonly Channel<Packet> _queue = Channel.CreateBounded<Packet>(new BoundedChannelOptions(1024)
    {
        SingleReader = true, SingleWriter = false, FullMode = BoundedChannelFullMode.Wait
    });
    private readonly Dictionary<ulong, Method> _methods = new();
    private readonly Dictionary<ulong, string> _modules = new();
    private readonly List<(ulong Start, uint Size)> _unloaded = new();
    private readonly List<object> _heapStats = new();
    private readonly Dictionary<string, StackCount> _stacks = new();
    private readonly Dictionary<(long, uint), ulong[]> _cpuParts = new();
    private long _dropped, _malformed, _cpu, _allocation, _noStack, _gc;
    private long _start, _end = long.MaxValue;
    private long _lastFlushedTimestamp;
    private bool _mapFull, _stacksFull;
    private long _allocationBytes;
    private int _methodNameCharacters;
    private volatile bool _rundownComplete;
    internal bool RundownComplete => _rundownComplete;
    internal long Dropped => Interlocked.Read(ref _dropped);
    internal ActivityTrace(int pid) => _pid = pid;
    internal void Begin() => Interlocked.Exchange(ref _start, Stopwatch.GetTimestamp());
    internal void End() => Interlocked.Exchange(ref _end, Stopwatch.GetTimestamp());

    // Callback copies only selected target events. Parsing and aggregation never block an ETW consumer.
    internal void OnEvent(ref Record r)
    {
        try
        {
            var h = r.Header;
            var kernel = h.Provider == StackProvider && h.Descriptor.Opcode == 32;
            if (kernel)
            {
                if (r.UserDataLength < 16 || Marshal.ReadInt32(r.UserData, 8) != _pid) return;
            }
            else if (h.ProcessId != _pid || (h.Provider != RuntimeProvider && h.Provider != RundownProvider)) return;
            if (!kernel && h.Descriptor.Id is not (1 or 2 or 4 or 10 or 143 or 144 or 146 or 152 or 153 or 154)) return;
            if (r.UserDataLength > 8192 || r.ExtendedDataCount > 16) { Interlocked.Increment(ref _dropped); return; }
            var data = new byte[r.UserDataLength];
            Marshal.Copy(r.UserData, data, 0, data.Length);
            ulong[] frames = [];
            if (!kernel && h.Descriptor.Id == 10)
            {
                for (var i = 0; i < r.ExtendedDataCount; i++)
                {
                    var ext = Marshal.PtrToStructure<ExtendedData>(r.ExtendedData + i * 16);
                    if (ext.Type is not (5 or 6) || ext.Size < 8) continue;
                    var width = ext.Type == 6 ? 8 : 4;
                    var count = Math.Min(64, (ext.Size - 8) / width);
                    frames = new ulong[count];
                    for (var f = 0; f < count; f++)
                        frames[f] = width == 8
                            ? unchecked((ulong)Marshal.ReadInt64((nint)ext.Pointer, 8 + f * width))
                            : unchecked((uint)Marshal.ReadInt32((nint)ext.Pointer, 8 + f * width));
                    break;
                }
            }
            if (!_queue.Writer.TryWrite(new Packet(h, data, frames, kernel))) Interlocked.Increment(ref _dropped);
        }
        catch { Interlocked.Increment(ref _malformed); } // Never throw across the native callback.
    }

    internal async Task ConsumeAsync()
    {
        await foreach (var p in _queue.Reader.ReadAllAsync())
        {
            try { Consume(p); }
            catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException or OverflowException)
            { Interlocked.Increment(ref _malformed); }
        }
        foreach (var frames in _cpuParts.Values) AddStack("Cpu", "", frames);
    }

    internal void Complete() => _queue.Writer.TryComplete();
    private void Consume(Packet p)
    {
        var b = p.Data.AsSpan();
        if (p.Kernel)
        {
            var time = BinaryPrimitives.ReadInt64LittleEndian(b);
            if (time < Interlocked.Read(ref _start) || time > Interlocked.Read(ref _end)) return;
            if (time <= _lastFlushedTimestamp) { Interlocked.Increment(ref _dropped); return; }
            var tid = BinaryPrimitives.ReadUInt32LittleEndian(b[12..]);
            var width = (p.Header.Flags & 0x20) != 0 ? 4 : 8;
            var count = Math.Min(64, (b.Length - 16) / width);
            var frames = new ulong[count];
            for (var i = 0; i < count; i++) frames[i] = width == 8
                ? BinaryPrimitives.ReadUInt64LittleEndian(b[(16 + i * width)..])
                : BinaryPrimitives.ReadUInt32LittleEndian(b[(16 + i * width)..]);
            // A profile stack may arrive as separate kernel and user fragments.
            var key = (time, tid);
            if (_cpuParts.TryGetValue(key, out var part))
                _cpuParts[key] = part.Concat(frames).Take(64).ToArray();
            else
            {
                _cpu++;
                if (_cpuParts.Count >= 8192)
                {
                    foreach (var old in _cpuParts.Keys.OrderBy(x => x.Item1).Take(4096).ToArray())
                    {
                        AddStack("Cpu", "", _cpuParts[old]);
                        _cpuParts.Remove(old);
                        _lastFlushedTimestamp = Math.Max(_lastFlushedTimestamp, old.Item1);
                    }
                }
                _cpuParts[key] = frames;
            }
            return;
        }
        var rundown = p.Header.Provider == RundownProvider;
        var id = p.Header.Descriptor.Id;
        if (rundown && id == 146) { _rundownComplete = true; return; }
        if ((!rundown && id == 152 || rundown && id is 153 or 154) && p.Header.Descriptor.Version <= 2)
        {
            var offset = 24;
            var path = ReadString(b, ref offset);
            if (_modules.Count < 4096) _modules[BinaryPrimitives.ReadUInt64LittleEndian(b)] = Path.GetFileName(path);
            else _mapFull = true;
            return;
        }
        if ((id == 143 || rundown && id == 144) && p.Header.Descriptor.Version <= 2)
        {
            if (b.Length < 42) { _malformed++; return; }
            var offset = 36;
            var ns = ReadString(b, ref offset);
            var name = ReadString(b, ref offset);
            var signature = ReadString(b, ref offset);
            var start = BinaryPrimitives.ReadUInt64LittleEndian(b[16..]);
            if (_methods.Count >= 50000 && !_methods.ContainsKey(start)) { _mapFull = true; return; }
            var chars = ns.Length + name.Length + signature.Length + 1;
            var oldChars = _methods.TryGetValue(start, out var old) ? old.Name.Length + old.Signature.Length : 0;
            if (_methodNameCharacters + chars - oldChars > 4 * 1024 * 1024) { _mapFull = true; return; }
            _methodNameCharacters += chars - oldChars;
            _methods[start] = new Method(start, BinaryPrimitives.ReadUInt32LittleEndian(b[24..]),
                ns + "." + name, signature, BinaryPrimitives.ReadUInt64LittleEndian(b[8..]));
            return;
        }
        // Dynamic unload means the address cannot be safely resolved from an end rundown alone.
        if (!rundown && id == 144 && b.Length >= 36)
        {
            var start = BinaryPrimitives.ReadUInt64LittleEndian(b[16..]);
            if (_methods.Remove(start, out var removed)) _methodNameCharacters -= removed.Name.Length + removed.Signature.Length;
            if (_unloaded.Count < 4096) _unloaded.Add((start, BinaryPrimitives.ReadUInt32LittleEndian(b[24..])));
            else _mapFull = true;
            return;
        }
        if (p.Header.Timestamp < Interlocked.Read(ref _start) || p.Header.Timestamp > Interlocked.Read(ref _end)) return;
        if (id == 2) _gc++;
        if (id == 4 && p.Header.Descriptor.Version is 1 or 2 && b.Length >= 64 && _heapStats.Count < 64)
        {
            _heapStats.Add(new { timestampQpc = p.Header.Timestamp,
                generation0Bytes = BinaryPrimitives.ReadUInt64LittleEndian(b),
                generation1Bytes = BinaryPrimitives.ReadUInt64LittleEndian(b[16..]),
                generation2Bytes = BinaryPrimitives.ReadUInt64LittleEndian(b[32..]),
                largeObjectHeapBytes = BinaryPrimitives.ReadUInt64LittleEndian(b[48..]) });
        }
        if (id != 10) return;
        if (p.Header.Descriptor.Version is < 2 or > 4) { _malformed++; return; }
        var pointerSize = (p.Header.Flags & 0x20) != 0 ? 4 : 8;
        var typeOffset = 18 + pointerSize;
        var type = ReadString(b, ref typeOffset);
        _allocation++;
        _allocationBytes = checked(_allocationBytes + (long)BinaryPrimitives.ReadUInt64LittleEndian(b[10..]));
        if (p.Frames.Length == 0) _noStack++;
        AddStack("Allocation", type, p.Frames);
    }

    private void AddStack(string kind, string type, ulong[] frames)
    {
        var key = kind + "|" + type + "|" + string.Join(",", frames.Select(x => x.ToString("x")));
        if (_stacks.TryGetValue(key, out var value)) { value.Count++; return; }
        if (_stacks.Count >= 4096) { _stacksFull = true; return; }
        _stacks[key] = new StackCount(kind, type, frames);
    }

    internal object Snapshot()
    {
        var map = _methods.Values.OrderBy(x => x.Start).ToArray();
        Method? Resolve(ulong address)
        {
            if (_unloaded.Any(x => address >= x.Start && address - x.Start < x.Size)) return null;
            var lo = 0; var hi = map.Length - 1;
            while (lo <= hi)
            {
                var m = lo + (hi - lo) / 2;
                if (map[m].Start > address) hi = m - 1; else lo = m + 1;
            }
            return hi >= 0 && address - map[hi].Start < map[hi].Size ? map[hi] : null;
        }
        var rows = _stacks.Values.Select(s => new
        {
            kind = s.Kind, sampledType = s.Type, count = s.Count,
            frames = s.Frames.Select(address =>
            {
                var method = Resolve(address);
                return new { address = "0x" + address.ToString("x"), method = method?.Name,
                    signature = method?.Signature, module = method == null ? null : _modules.GetValueOrDefault(method.ModuleId) };
            }).ToArray()
        }).ToArray();
        return new
        {
            cpuSamples = _cpu, allocationSamples = _allocation, allocationTickTotalBytes = _allocationBytes,
            allocationWithoutStack = _noStack, gcCompleted = _gc, methodCount = map.Length,
            rundownComplete = RundownComplete, droppedEvents = Dropped, malformedEvents = _malformed,
            methodMapLimited = _mapFull, stackTableLimited = _stacksFull,
            naturalGcHeapSamples = _heapStats,
            cpuSamplesWithManagedMethod = rows.Where(x => x.kind == "Cpu" && x.frames.Any(f => f.method != null)).Sum(x => x.count),
            allocationSamplesWithManagedMethod = rows.Where(x => x.kind == "Allocation" && x.frames.Any(f => f.method != null)).Sum(x => x.count),
            // Keep unresolved frames visible. Allocation bytes are NOT assigned to the last sampled type.
            stacks = rows.OrderByDescending(x => x.count).Take(100).ToArray(),
            limitations = new[] { "Allocation samples locate allocation paths, not object retention roots.",
                "SampledType is the object crossing an allocation tick, not the type of all tick bytes.",
                "Unresolved native/NGen/R2R frames require matching symbols. No heap walk or forced GC was performed." }
        };
    }

    private static string ReadString(ReadOnlySpan<byte> bytes, ref int offset)
    {
        var start = offset;
        while (offset + 1 < bytes.Length && offset - start <= 2048)
        {
            if (bytes[offset] == 0 && bytes[offset + 1] == 0)
            {
                var value = Encoding.Unicode.GetString(bytes[start..offset]);
                offset += 2;
                return value;
            }
            offset += 2;
        }
        throw new ArgumentException("Invalid ETW Unicode string");
    }

    private sealed record Packet(Header Header, byte[] Data, ulong[] Frames, bool Kernel);
    private sealed record Method(ulong Start, uint Size, string Name, string Signature, ulong ModuleId);
    private sealed class StackCount(string kind, string type, ulong[] frames)
    {
        public string Kind { get; } = kind;
        public string Type { get; } = type;
        public ulong[] Frames { get; } = frames;
        public long Count { get; set; } = 1;
    }
}
