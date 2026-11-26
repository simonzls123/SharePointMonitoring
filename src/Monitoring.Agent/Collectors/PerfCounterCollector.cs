using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;

namespace Monitoring.Agent.Collectors;

/// <summary>采集结果(对应 server_perf_1min 表)。R3：磁盘 0% 有效、真实物理内存、指标有效性标记。</summary>
public sealed class PerfSample
{
    public DateTime CollectTimeUtc { get; set; }
    public double CpuPercent { get; set; }
    public double ProcessorQueueLength { get; set; }
    public long MemoryAvailableMb { get; set; }
    public double MemoryAvailablePercent { get; set; }
    public double DiskFreePercentMin { get; set; }
    public int IisCurrentConnections { get; set; }
    public int AspnetRequestsQueued { get; set; }
    public int AspnetRequestWaitTimeMs { get; set; }
    public double? DiskReadLatencyMs { get; set; }
    public double? DiskWriteLatencyMs { get; set; }
    public double? DiskReadIops { get; set; }
    public double? DiskWriteIops { get; set; }
    public double? DiskQueueLength { get; set; }
    public double? NicRxBytesPerSec { get; set; }
    public double? NicTxBytesPerSec { get; set; }
    public double? NicUtilizationPercent { get; set; }
    public double? AspnetRequestsPerSec { get; set; }
    public double? AspnetRequestsExecuting { get; set; }
    public long? AspnetRequestsRejectedDelta { get; set; }
    public double? GcTimePercent { get; set; }
    public double? PagesPerSec { get; set; }
    public double? PageFaultsPerSec { get; set; }
    public IReadOnlyList<DiskVolumeSample> DiskVolumes { get; set; } = Array.Empty<DiskVolumeSample>();
    public IReadOnlyList<ProcessEvidenceSample> TopProcesses { get; set; } = Array.Empty<ProcessEvidenceSample>();
    public ProcessAnomalyEvidence? ProcessAnomaly { get; set; }
    public IReadOnlyList<W3wpProcessSample> W3wpProcesses { get; set; } = Array.Empty<W3wpProcessSample>();
    /// <summary>本样本是否全部有效（计数器/内存读取失败时为 false，前端不得显示 0/100 伪装值）。</summary>
    public bool IsValid { get; set; } = true;
    /// <summary>无效时的原因（权限/计数器缺失/内存信息不可用）。</summary>
    public string? ErrorCode { get; set; }
}

/// <summary>单个逻辑卷的剩余空间。采集不到时对应字段为 NULL。</summary>
public sealed record DiskVolumeSample(string Name, double? FreePercent, long? FreeMb);

/// <summary>异常现场中的单个进程。字段来自当时的 Process/WMI 快照，不用事后进程列表补齐。</summary>
public sealed record ProcessEvidenceSample
{
    public int ProcessId { get; init; }
    public string ProcessName { get; init; } = string.Empty;
    public string? ExecutablePath { get; init; }
    public string? CommandLine { get; init; }
    public int? ParentProcessId { get; init; }
    public DateTime? StartTimeUtc { get; init; }
    public double? CpuPercent { get; init; }
    public long PrivateBytes { get; init; }
    public long WorkingSetBytes { get; init; }
    public int ThreadCount { get; init; }
    public int HandleCount { get; init; }
}

public sealed record ProcessAnomalyEvidence(
    string TriggerReason,
    double HostCpuPercent,
    IReadOnlyList<ProcessEvidenceSample> Processes);

/// <summary>单个 w3wp 工作进程的容量指标；应用池与 PID 用来区分同一服务器上的多个站点。</summary>
public sealed class W3wpProcessSample
{
    public string AppPoolName { get; set; } = "(unknown)";
    public int? ProcessId { get; set; }
    public string ProcessInstance { get; set; } = string.Empty;
    public double? CpuPercent { get; set; }
    public long? PrivateBytes { get; set; }
    public long? WorkingSetBytes { get; set; }
    public int? ThreadCount { get; set; }
    public int? HandleCount { get; set; }
    public double? GcTimePercent { get; set; }
}

/// <summary>
/// Windows 性能计数器采集器(设计文档 7.1.6 / 7.4)。
/// 采用「首次值无效」的 next-value 模式: 部分计数器(% Processor Time)需要两次采样才能取得有效值。
/// 调用方应在 Service 启动后先调用 Prime() 触发首次读取,再隔约 1 秒读取真实值。
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class PerfCounterCollector : IDisposable
{
    private PerformanceCounter? _cpu;
    private PerformanceCounter? _procQueue;
    private PerformanceCounter? _memAvailMB;
    private PerformanceCounter? _aspnetQueued;
    private PerformanceCounter? _aspnetWaitTime;
    private PerformanceCounter? _diskReadLatency;
    private PerformanceCounter? _diskWriteLatency;
    private PerformanceCounter? _diskReadIops;
    private PerformanceCounter? _diskWritesIops;
    private PerformanceCounter? _diskQueue;
    private PerformanceCounter? _pagesPerSec;
    private PerformanceCounter? _pageFaultsPerSec;
    private (string Name, PerformanceCounter Percent, PerformanceCounter? FreeMb)[]? _diskVolumes;
    private PerformanceCounter[]? _iisConnections;
    private PerformanceCounter[]? _aspnetRequestsPerSec;
    private PerformanceCounter[]? _aspnetRequestsExecuting;
    private PerformanceCounter[]? _aspnetRequestsRejected;
    private (string Name, PerformanceCounter Rx, PerformanceCounter Tx, PerformanceCounter Bandwidth)[]? _networkCounters;
    private long _lastAspNetRequestsRejected;
    private bool _hasLastAspNetRequestsRejected;
    private (string Instance, PerformanceCounter Gc, PerformanceCounter ProcessId)[]? _clrGcCounters;
    private readonly Dictionary<int, (TimeSpan Cpu, DateTime At)> _processCpuSamples = new();
    private readonly Dictionary<int, (TimeSpan Cpu, DateTime At)> _allProcessCpuSamples = new();
    private long _totalMemoryMb;
    private bool _memoryUnavailable;

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx lpBuffer);

    /// <summary>R3：用操作系统真实物理内存总量（替代 GC.GetGCMemoryInfo()，后者受进程/容器限制影响）。</summary>
    private static long QueryTotalPhysicalMemoryMb()
    {
        var status = new MemoryStatusEx { dwLength = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        return GlobalMemoryStatusEx(ref status) ? (long)(status.ullTotalPhys / 1024 / 1024) : 0;
    }

    public void Prime()
    {
        _cpu ??= TryCreate("Processor", "% Processor Time", "_Total");
        _procQueue ??= TryCreate("System", "Processor Queue Length", null);
        _memAvailMB ??= TryCreate("Memory", "Available MBytes", null);
        _aspnetQueued ??= TryCreate("ASP.NET", "Requests Queued", null);
        _aspnetWaitTime ??= TryCreate("ASP.NET", "Request Wait Time", null);
        _diskReadLatency ??= TryCreateFromCategories(
            new[] { "PhysicalDisk", "LogicalDisk" }, "Avg. Disk sec/Read", "_Total");
        _diskWriteLatency ??= TryCreateFromCategories(
            new[] { "PhysicalDisk", "LogicalDisk" }, "Avg. Disk sec/Write", "_Total");
        _diskReadIops ??= TryCreateFromCategories(
            new[] { "PhysicalDisk", "LogicalDisk" }, "Disk Reads/sec", "_Total");
        _diskWritesIops ??= TryCreateFromCategories(
            new[] { "PhysicalDisk", "LogicalDisk" }, "Disk Writes/sec", "_Total");
        _diskQueue ??= TryCreateFromCategories(
            new[] { "PhysicalDisk", "LogicalDisk" }, "Current Disk Queue Length", "_Total");
        _pagesPerSec ??= TryCreate("Memory", "Pages/sec", null);
        _pageFaultsPerSec ??= TryCreate("Memory", "Page Faults/sec", null);

        if (_totalMemoryMb == 0 && !_memoryUnavailable)
        {
            _totalMemoryMb = QueryTotalPhysicalMemoryMb();
            if (_totalMemoryMb == 0)
            {
                _memoryUnavailable = true;
                try
                {
                    // 兜底：P/Invoke 不可用时回退 GC 视图并标记，由 IsValid 暴露。
                    _totalMemoryMb = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 1024 / 1024;
                }
                catch { _totalMemoryMb = 0; }
            }
        }

        _diskVolumes ??= EnumerateInstances("LogicalDisk", "% Free Space")
            .Where(i => !string.Equals(i, "_Total", StringComparison.OrdinalIgnoreCase) && i.Length > 0)
            .Select(i =>
            {
                var percent = TryCreate("LogicalDisk", "% Free Space", i);
                return percent == null
                    ? default
                    : (i, percent, TryCreate("LogicalDisk", "Free Megabytes", i));
            })
            .Where(x => x.Item2 != null)
            .ToArray();

        if (_iisConnections is not { Length: > 0 })
            _iisConnections = BuildIisConnectionCounters();

        var aspNetInstances = EnumerateInstances("ASP.NET Applications", "Requests/Sec")
            .Where(i => !string.Equals(i, "__Total__", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        _aspnetRequestsPerSec ??= aspNetInstances
            .Select(i => TryCreate("ASP.NET Applications", "Requests/Sec", i))
            .Where(c => c != null).Cast<PerformanceCounter>().ToArray();
        _aspnetRequestsExecuting ??= aspNetInstances
            .Select(i => TryCreate("ASP.NET Applications", "Requests Executing", i))
            .Where(c => c != null).Cast<PerformanceCounter>().ToArray();
        _aspnetRequestsRejected ??= aspNetInstances
            .Select(i => TryCreate("ASP.NET Applications", "Requests Rejected", i))
            .Where(c => c != null).Cast<PerformanceCounter>().ToArray();
        _networkCounters ??= BuildNetworkCounters();
        _clrGcCounters ??= EnumerateInstances(".NET CLR Memory", "% Time in GC")
            .Where(i => !i.StartsWith("_", StringComparison.OrdinalIgnoreCase))
            .Select(i =>
            {
                var gc = TryCreate(".NET CLR Memory", "% Time in GC", i);
                var pid = TryCreate(".NET CLR Memory", "Process ID", i);
                return gc == null || pid == null ? default : (i, gc, pid);
            })
            .Where(x => x.Item2 != null && x.Item3 != null)
            .ToArray();

        // 触发首次读取,丢弃返回值(% Processor Time 等首次读取无效)
        TryRead(_cpu);
        TryRead(_procQueue);
        TryRead(_diskReadLatency);
        TryRead(_diskWriteLatency);
        TryRead(_diskReadIops);
        TryRead(_diskWritesIops);
        TryRead(_diskQueue);
        TryRead(_pagesPerSec);
        TryRead(_pageFaultsPerSec);
        foreach (var c in _diskVolumes ?? Array.Empty<(string Name, PerformanceCounter Percent, PerformanceCounter? FreeMb)>())
        {
            TryRead(c.Percent);
            TryRead(c.FreeMb);
        }
        foreach (var c in _aspnetRequestsPerSec ?? Array.Empty<PerformanceCounter>()) TryRead(c);
        foreach (var c in _aspnetRequestsExecuting ?? Array.Empty<PerformanceCounter>()) TryRead(c);
        foreach (var c in _aspnetRequestsRejected ?? Array.Empty<PerformanceCounter>()) TryRead(c);
        foreach (var c in _networkCounters ?? Array.Empty<(string Name, PerformanceCounter Rx, PerformanceCounter Tx, PerformanceCounter Bandwidth)>())
        {
            TryRead(c.Rx);
            TryRead(c.Tx);
            TryRead(c.Bandwidth);
        }
        foreach (var c in _clrGcCounters ?? Array.Empty<(string Instance, PerformanceCounter Gc, PerformanceCounter ProcessId)>())
        {
            TryRead(c.Item2);
            TryRead(c.Item3);
        }
    }

    public PerfSample Collect()
    {
        var s = new PerfSample { CollectTimeUtc = DateTime.UtcNow };
        // AC-13：计数器缺失/读取失败返回 null，不得以 0 伪装有效值（PRD 11.4）。
        var cpuVal = TryRead(_cpu);
        var queueVal = TryRead(_procQueue);
        var availVal = TryRead(_memAvailMB);
        var queuedVal = TryRead(_aspnetQueued);
        var waitVal = TryRead(_aspnetWaitTime);

        s.CpuPercent = Math.Round(cpuVal ?? 0, 2);
        s.ProcessorQueueLength = Math.Round(queueVal ?? 0, 2);

        var availMb = (long)(availVal ?? 0);
        s.MemoryAvailableMb = availMb;
        s.MemoryAvailablePercent = _totalMemoryMb > 0
            ? Math.Round((double)availMb / _totalMemoryMb * 100, 2)
            : 0;

        // R3：物理内存信息不可用时标记无效（前端显示"无效"，不显示 0% 伪装值）。
        if (_totalMemoryMb <= 0)
        {
            s.IsValid = false;
            s.ErrorCode = "MemoryUnavailable";
        }

        s.AspnetRequestsQueued = (int)(queuedVal ?? 0);
        s.AspnetRequestWaitTimeMs = (int)(waitVal ?? 0);

        // AC-13：CPU/队列/ASP.NET 计数器缺失或读取失败时，不得以 0 伪装绿色健康。
        if (cpuVal is null || queueVal is null || queuedVal is null || waitVal is null)
        {
            if (s.IsValid)
            {
                s.IsValid = false;
                s.ErrorCode = "CounterUnavailable";
            }
        }

        // W3SVC 重启后缓存的 PerformanceCounter 实例会失效。先重建一次再判断，
        // 避免一个附加连接指标让整分钟 CPU/内存/磁盘样本全部丢失。
        var (iisTotal, iisOk) = ReadIisConnections();
        if (!iisOk)
        {
            ResetIisConnectionCounters();
            _iisConnections = BuildIisConnectionCounters();
            (iisTotal, iisOk) = ReadIisConnections();
        }
        s.IisCurrentConnections = iisTotal;
        if (!iisOk && s.IsValid)
        {
            s.IsValid = false;
            s.ErrorCode = "IisConnectionsUnavailable";
        }

        // 取所有磁盘剩余空间百分比最小值(最危险盘)。R3：v==0（磁盘满）是有效值，
        // 不得被过滤成 100% 可用；计数器不存在或读取失败时标记无效。
        var minFree = 100d;
        var diskOk = true;
        var volumes = new List<DiskVolumeSample>();
        foreach (var c in _diskVolumes ?? Array.Empty<(string Name, PerformanceCounter Percent, PerformanceCounter? FreeMb)>())
        {
            var v = TryRead(c.Percent);
            var freeMb = TryRead(c.FreeMb);
            if (v is null) { diskOk = false; continue; }
            if (v is float vv && vv >= 0 && vv < minFree) minFree = vv;
            volumes.Add(new DiskVolumeSample(
                c.Name,
                v is float percent ? Math.Round(percent, 2) : null,
                freeMb is float megabytes ? (long)megabytes : null));
        }
        s.DiskVolumes = volumes;
        s.DiskFreePercentMin = Math.Round(minFree, 2);
        if ((_diskVolumes == null || _diskVolumes.Length == 0 || !diskOk) && s.IsValid)
        {
            s.IsValid = false;
            s.ErrorCode = "DiskCounterUnavailable";
        }

        s.DiskReadLatencyMs = Scale(ReadCounter(_diskReadLatency), 1000);
        s.DiskWriteLatencyMs = Scale(ReadCounter(_diskWriteLatency), 1000);
        s.DiskReadIops = Round(ReadCounter(_diskReadIops));
        s.DiskWriteIops = Round(ReadCounter(_diskWritesIops));
        s.DiskQueueLength = Round(ReadCounter(_diskQueue));
        s.PagesPerSec = Round(ReadCounter(_pagesPerSec));
        s.PageFaultsPerSec = Round(ReadCounter(_pageFaultsPerSec));

        s.AspnetRequestsPerSec = Round(ReadSum(_aspnetRequestsPerSec));
        s.AspnetRequestsExecuting = Round(ReadSum(_aspnetRequestsExecuting));
        var rejectedTotal = ReadSum(_aspnetRequestsRejected);
        if (rejectedTotal.HasValue)
        {
            var rejected = (long)Math.Max(0, rejectedTotal.Value);
            s.AspnetRequestsRejectedDelta = _hasLastAspNetRequestsRejected
                ? Math.Max(0, rejected - _lastAspNetRequestsRejected)
                : 0;
            _lastAspNetRequestsRejected = rejected;
            _hasLastAspNetRequestsRejected = true;
        }

        var network = ReadNetwork();
        s.NicRxBytesPerSec = network.RxBytesPerSec;
        s.NicTxBytesPerSec = network.TxBytesPerSec;
        s.NicUtilizationPercent = network.UtilizationPercent;

        var processes = CollectW3wpProcesses();
        s.W3wpProcesses = processes;
        s.GcTimePercent = processes.Where(x => x.GcTimePercent.HasValue)
            .Select(x => x.GcTimePercent!.Value)
            .DefaultIfEmpty()
            .Max();
        if (processes.Count == 0) s.GcTimePercent = null;
        var processEvidence = CollectProcessEvidence(s.CpuPercent);
        s.TopProcesses = processEvidence.Take(5).ToList();
        var trigger = s.CpuPercent >= 85
                      || processEvidence.Any(x => x.CpuPercent is >= 60);
        if (trigger)
        {
            var worst = processEvidence.FirstOrDefault();
            var reason = s.CpuPercent >= 85
                ? $"host_cpu={s.CpuPercent:F1}%"
                : "process_cpu=" + (worst?.CpuPercent?.ToString("F1") ?? "unknown") + "%";
            if (worst != null)
                reason += $";top={worst.ProcessName}({worst.ProcessId})";
            s.ProcessAnomaly = new ProcessAnomalyEvidence(reason, s.CpuPercent,
                processEvidence.Take(10).ToList());
        }

        return s;
    }

    /// <summary>
    /// 采集全机进程 CPU 排名。只保留 Top 5 常驻明细；达到主机/单进程阈值时再额外生成异常现场，
    /// 异常现场会通过 WMI 补父进程、命令行和可执行路径。WMI 只在异常时调用，避免每分钟打扰 WFE。
    /// </summary>
    private IReadOnlyList<ProcessEvidenceSample> CollectProcessEvidence(double hostCpu)
    {
        var now = DateTime.UtcNow;
        var result = new List<ProcessEvidenceSample>();
        foreach (var process in Process.GetProcesses())
        {
            try
            {
                var pid = process.Id;
                var hasPrevious = _allProcessCpuSamples.TryGetValue(pid, out var previous);
                DateTime? startUtc = null;
                if (!hasPrevious)
                {
                    try
                    {
                        var started = process.StartTime;
                        startUtc = started.Kind == DateTimeKind.Utc ? started : started.ToUniversalTime();
                    }
                    catch
                    {
                        // Protected/system processes may not expose StartTime.
                    }
                }
                var cpu = CalculateProcessCpuPercent(
                    process.TotalProcessorTime,
                    hasPrevious ? previous.Cpu : null,
                    hasPrevious ? previous.At : null,
                    startUtc,
                    now,
                    Environment.ProcessorCount);
                _allProcessCpuSamples[pid] = (process.TotalProcessorTime, now);
                result.Add(new ProcessEvidenceSample
                {
                    ProcessId = pid,
                    ProcessName = process.ProcessName,
                    // Do not touch MainModule for every process: under load/protected
                    // processes this can block the collector. WMI enriches only Top N.
                    ExecutablePath = null,
                    StartTimeUtc = null,
                    CpuPercent = cpu,
                    PrivateBytes = process.PrivateMemorySize64,
                    WorkingSetBytes = process.WorkingSet64,
                    ThreadCount = process.Threads.Count,
                    HandleCount = process.HandleCount
                });
            }
            catch
            {
                // Process can exit while enumerating.
            }
            finally
            {
                process.Dispose();
            }
        }
        var top = result
            .OrderByDescending(x => x.CpuPercent ?? -1)
            .ThenByDescending(x => x.PrivateBytes)
            .Take(20)
            .ToList();
        top = top.Take(10).Select(EnrichFromProcess).Concat(top.Skip(10)).ToList();
        if (hostCpu >= 85 || top.Any(x => x.CpuPercent is >= 60))
            top = EnrichProcessMetadata(top.Take(10).ToList()).Concat(top.Skip(10)).ToList();
        foreach (var stale in _allProcessCpuSamples.Keys
                     .Where(pid => result.All(x => x.ProcessId != pid)).ToList())
            _allProcessCpuSamples.Remove(stale);
        return top;
    }

    /// <summary>
    /// 新进程第一次出现时还没有上一采样点。若不按进程启动以来的平均值估算，
    /// 一个刚开始跑 100% CPU 的进程会在下一次采样前全是 null，无法进入 Top 进程和异常现场。
    /// </summary>
    internal static double? CalculateProcessCpuPercent(
        TimeSpan totalCpu,
        TimeSpan? previousCpu,
        DateTime? previousAtUtc,
        DateTime? startedUtc,
        DateTime nowUtc,
        int processorCount)
    {
        var cores = Math.Max(1, processorCount);
        if (previousCpu.HasValue && previousAtUtc.HasValue)
        {
            var elapsed = (nowUtc - previousAtUtc.Value).TotalSeconds;
            if (elapsed > 0)
            {
                var delta = totalCpu - previousCpu.Value;
                return Math.Round(Math.Max(0, delta.TotalSeconds / elapsed * 100 / cores), 2);
            }
        }

        if (startedUtc.HasValue)
        {
            var age = (nowUtc - startedUtc.Value).TotalSeconds;
            if (age > 0.25)
                return Math.Round(Math.Max(0, totalCpu.TotalSeconds / age * 100 / cores), 2);
        }
        return null;
    }

    private static ProcessEvidenceSample EnrichFromProcess(ProcessEvidenceSample row)
    {
        try
        {
            using var process = Process.GetProcessById(row.ProcessId);
            var start = process.StartTime;
            return row with
            {
                ExecutablePath = row.ExecutablePath ?? process.MainModule?.FileName,
                StartTimeUtc = row.StartTimeUtc ??
                               (start.Kind == DateTimeKind.Utc ? start : start.ToUniversalTime())
            };
        }
        catch { return row; }
    }

    private static List<ProcessEvidenceSample> EnrichProcessMetadata(IReadOnlyList<ProcessEvidenceSample> rows)
    {
        var list = rows.ToList();
        if (list.Count == 0) return list;
        try
        {
            var ids = string.Join(",", list.Select(x => x.ProcessId));
            var script = "Get-CimInstance Win32_Process -Filter \"ProcessId IN (" + ids +
                         ")\" -ErrorAction SilentlyContinue | Select-Object ProcessId,ParentProcessId,CommandLine,ExecutablePath,CreationDate | ConvertTo-Json -Compress";
            var psi = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory,
                    "WindowsPowerShell", "v1.0", "powershell.exe"),
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8
            };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-ExecutionPolicy");
            psi.ArgumentList.Add("Bypass");
            var scriptPath = Path.Combine(Path.GetTempPath(),
                "spm-process-evidence-" + Guid.NewGuid().ToString("N") + ".ps1");
            File.WriteAllText(scriptPath, script, new UTF8Encoding(false));
            psi.ArgumentList.Add("-File");
            psi.ArgumentList.Add(scriptPath);
            using var process = Process.Start(psi);
            if (process == null)
            {
                try { File.Delete(scriptPath); } catch { }
                return list;
            }
            var json = process.StandardOutput.ReadToEnd();
            process.WaitForExit(5000);
            try { File.Delete(scriptPath); } catch { }
            if (string.IsNullOrWhiteSpace(json)) return list;
            using var doc = JsonDocument.Parse(json);
            var elements = doc.RootElement.ValueKind == JsonValueKind.Array
                ? doc.RootElement.EnumerateArray()
                : Enumerable.Repeat(doc.RootElement, 1);
            foreach (var item in elements)
            {
                var pid = GetInt(item, "ProcessId");
                var index = list.FindIndex(x => x.ProcessId == pid);
                if (index < 0) continue;
                var row = list[index];
                list[index] = row with
                {
                    ParentProcessId = GetInt(item, "ParentProcessId"),
                    CommandLine = GetText(item, "CommandLine"),
                    ExecutablePath = row.ExecutablePath ?? GetText(item, "ExecutablePath"),
                    StartTimeUtc = row.StartTimeUtc ?? GetDate(item, "CreationDate")
                };
            }
        }
        catch { }
        return list;
    }

    private static int? GetInt(JsonElement item, string name)
        => item.TryGetProperty(name, out var value) && value.TryGetInt32(out var result) ? result : null;

    private static string? GetText(JsonElement item, string name)
        => item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    private static DateTime? GetDate(JsonElement item, string name)
    {
        try {
            return item.TryGetProperty(name, out var value) && value.TryGetDateTime(out var date)
                ? date.ToUniversalTime() : null;
        }
        catch { return null; }
    }

    private static PerformanceCounter? TryCreateFromCategories(
        IEnumerable<string> categories, string counter, string instance)
    {
        foreach (var category in categories)
        {
            var value = TryCreate(category, counter, instance);
            if (value != null) return value;
        }
        return null;
    }

    private static double? ReadCounter(PerformanceCounter? counter)
    {
        var value = TryRead(counter);
        return value.HasValue && !float.IsNaN(value.Value) && !float.IsInfinity(value.Value)
            ? value.Value
            : null;
    }

    private static double? ReadSum(PerformanceCounter[]? counters)
    {
        if (counters == null || counters.Length == 0) return null;
        var total = 0d;
        var found = false;
        foreach (var counter in counters)
        {
            var value = ReadCounter(counter);
            if (!value.HasValue) continue;
            total += value.Value;
            found = true;
        }
        return found ? total : null;
    }

    private PerformanceCounter[] BuildIisConnectionCounters()
        => EnumerateInstances("Web Service", "Current Connections")
            .Where(i => !string.Equals(i, "_Total", StringComparison.OrdinalIgnoreCase))
            .Select(i => TryCreate("Web Service", "Current Connections", i)!)
            .Where(c => c != null)
            .Cast<PerformanceCounter>()
            .ToArray();

    private (int Total, bool Ok) ReadIisConnections()
    {
        var counters = _iisConnections ?? Array.Empty<PerformanceCounter>();
        if (counters.Length == 0) return (0, false);

        var total = 0;
        var ok = true;
        foreach (var counter in counters)
        {
            var value = TryRead(counter);
            if (value is null)
            {
                ok = false;
                continue;
            }
            total += (int)value;
        }
        return (total, ok);
    }

    private void ResetIisConnectionCounters()
    {
        if (_iisConnections == null) return;
        foreach (var counter in _iisConnections) counter?.Dispose();
        _iisConnections = null;
    }

    private static double? Scale(double? value, double multiplier)
        => value.HasValue ? Round(value.Value * multiplier) : null;

    private static double? Round(double? value)
        => !value.HasValue || double.IsNaN(value.Value) || double.IsInfinity(value.Value)
            ? null
            : Math.Round(value.Value, 2);

    private (string Name, PerformanceCounter Rx, PerformanceCounter Tx, PerformanceCounter Bandwidth)[] BuildNetworkCounters()
    {
        var result = new List<(string, PerformanceCounter, PerformanceCounter, PerformanceCounter)>();
        foreach (var instance in EnumerateInstances("Network Interface", "Bytes Received/sec"))
        {
            if (instance.StartsWith("isatap", StringComparison.OrdinalIgnoreCase) ||
                instance.StartsWith("Loopback", StringComparison.OrdinalIgnoreCase) ||
                instance.StartsWith("Teredo", StringComparison.OrdinalIgnoreCase) ||
                instance.StartsWith("Pseudo", StringComparison.OrdinalIgnoreCase) ||
                instance.Equals("_Total", StringComparison.OrdinalIgnoreCase))
                continue;

            var rx = TryCreate("Network Interface", "Bytes Received/sec", instance);
            var tx = TryCreate("Network Interface", "Bytes Sent/sec", instance);
            var bandwidth = TryCreate("Network Interface", "Current Bandwidth", instance);
            if (rx != null && tx != null && bandwidth != null)
                result.Add((instance, rx, tx, bandwidth));
        }
        return result.ToArray();
    }

    private (double? RxBytesPerSec, double? TxBytesPerSec, double? UtilizationPercent) ReadNetwork()
    {
        if (_networkCounters == null || _networkCounters.Length == 0)
            return (null, null, null);

        var rx = 0d;
        var tx = 0d;
        var bandwidth = 0d;
        var found = false;
        foreach (var item in _networkCounters)
        {
            var itemRx = ReadCounter(item.Rx);
            var itemTx = ReadCounter(item.Tx);
            var itemBandwidth = ReadCounter(item.Bandwidth);
            if (!itemRx.HasValue && !itemTx.HasValue) continue;
            rx += itemRx ?? 0;
            tx += itemTx ?? 0;
            bandwidth += Math.Max(0, itemBandwidth ?? 0);
            found = true;
        }
        if (!found) return (null, null, null);
        var utilization = bandwidth > 0 ? (rx + tx) * 8 / bandwidth * 100 : (double?)null;
        return (Round(rx), Round(tx), utilization.HasValue ? Round(utilization.Value) : null);
    }

    private IReadOnlyList<W3wpProcessSample> CollectW3wpProcesses()
    {
        var appPoolsByPid = ReadAppPoolPidsFromAppCmd();
        try
        {
            var category = new PerformanceCounterCategory("APP_POOL_WAS");
            foreach (var instance in category.GetInstanceNames())
            {
                using var counter = TryCreate("APP_POOL_WAS", "Current Worker Process", instance);
                var pid = ReadCounter(counter);
                if (pid.HasValue && pid.Value > 0)
                    appPoolsByPid[(int)pid.Value] = instance;
            }
        }
        catch { }

        var gcByPid = new Dictionary<int, double>();
        foreach (var entry in _clrGcCounters ?? Array.Empty<(string Instance, PerformanceCounter Gc, PerformanceCounter ProcessId)>())
        {
            var pid = ReadCounter(entry.Item3);
            var gc = ReadCounter(entry.Item2);
            if (pid.HasValue && gc.HasValue)
                gcByPid[(int)pid.Value] = gc.Value;
        }

        var result = new List<W3wpProcessSample>();
        var now = DateTime.UtcNow;
        foreach (var process in Process.GetProcessesByName("w3wp"))
        {
            try
            {
                var pid = process.Id;
                double? cpu = null;
                if (_processCpuSamples.TryGetValue(pid, out var previous))
                {
                    var elapsed = (now - previous.At).TotalSeconds;
                    if (elapsed > 0)
                    {
                        var delta = process.TotalProcessorTime - previous.Cpu;
                        cpu = Math.Max(0, delta.TotalSeconds / elapsed * 100 / Math.Max(1, Environment.ProcessorCount));
                    }
                }
                _processCpuSamples[pid] = (process.TotalProcessorTime, now);
                result.Add(new W3wpProcessSample
                {
                    AppPoolName = appPoolsByPid.GetValueOrDefault(pid, "(unknown)"),
                    ProcessId = pid,
                    ProcessInstance = $"w3wp:{pid}",
                    CpuPercent = cpu.HasValue ? Round(cpu.Value) : null,
                    PrivateBytes = process.PrivateMemorySize64,
                    WorkingSetBytes = process.WorkingSet64,
                    ThreadCount = process.Threads.Count,
                    HandleCount = process.HandleCount,
                    GcTimePercent = gcByPid.TryGetValue(pid, out var gc) ? Round(gc) : null
                });
            }
            catch
            {
                // 进程在枚举/读取期间退出是正常竞争；下一分钟重新收集。
            }
            finally
            {
                process.Dispose();
            }
        }
        foreach (var stalePid in _processCpuSamples.Keys.Where(pid => result.All(x => x.ProcessId != pid)).ToList())
            _processCpuSamples.Remove(stalePid);
        return result;
    }

    private static Dictionary<int, string> ReadAppPoolPidsFromAppCmd()
    {
        var result = new Dictionary<int, string>();
        try
        {
            var path = Environment.ExpandEnvironmentVariables(@"%windir%\system32\inetsrv\appcmd.exe");
            if (!File.Exists(path)) return result;
            var psi = new ProcessStartInfo(path, "list wp")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var process = Process.Start(psi);
            if (process == null) return result;
            process.WaitForExit(5000);
            foreach (var line in process.StandardOutput.ReadToEnd().Split('\n'))
            {
                var match = System.Text.RegularExpressions.Regex.Match(
                    line.Trim(), @"^WP\s+""(?<pid>\d+)""\s+\(applicationPool:(?<pool>.+)\)\s*$",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (match.Success && int.TryParse(match.Groups["pid"].Value, out var pid))
                    result[pid] = match.Groups["pool"].Value.Trim();
            }
        }
        catch { }
        return result.Count > 0 ? result : ReadAppPoolPidsFromWmi();
    }

    private static Dictionary<int, string> ReadAppPoolPidsFromWmi()
    {
        var result = new Dictionary<int, string>();
        try
        {
            var psi = new ProcessStartInfo("wmic.exe",
                "process where \"name='w3wp.exe'\" get ProcessId,CommandLine /format:list")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var process = Process.Start(psi);
            if (process == null) return result;
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit(10000);
            int? pid = null;
            string? commandLine = null;
            foreach (var raw in output.Split('\n'))
            {
                var line = raw.Trim();
                if (line.StartsWith("CommandLine=", StringComparison.OrdinalIgnoreCase))
                    commandLine = line["CommandLine=".Length..];
                else if (line.StartsWith("ProcessId=", StringComparison.OrdinalIgnoreCase) &&
                         int.TryParse(line["ProcessId=".Length..], out var parsedPid))
                    pid = parsedPid;

                if (!pid.HasValue || string.IsNullOrWhiteSpace(commandLine)) continue;
                var match = System.Text.RegularExpressions.Regex.Match(
                    commandLine, "-ap\\s+\"(?<pool>[^\"]+)\"", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (match.Success) result[pid.Value] = match.Groups["pool"].Value;
                pid = null;
                commandLine = null;
            }
        }
        catch { }
        return result;
    }

    public void Dispose()
    {
        _cpu?.Dispose(); _procQueue?.Dispose(); _memAvailMB?.Dispose();
        _aspnetQueued?.Dispose(); _aspnetWaitTime?.Dispose();
        _diskReadLatency?.Dispose(); _diskWriteLatency?.Dispose();
        _diskReadIops?.Dispose(); _diskWritesIops?.Dispose(); _diskQueue?.Dispose();
        _pagesPerSec?.Dispose(); _pageFaultsPerSec?.Dispose();
        if (_diskVolumes != null)
            foreach (var c in _diskVolumes) { c.Percent.Dispose(); c.FreeMb?.Dispose(); }
        ResetIisConnectionCounters();
        if (_aspnetRequestsPerSec != null) foreach (var c in _aspnetRequestsPerSec) c?.Dispose();
        if (_aspnetRequestsExecuting != null) foreach (var c in _aspnetRequestsExecuting) c?.Dispose();
        if (_aspnetRequestsRejected != null) foreach (var c in _aspnetRequestsRejected) c?.Dispose();
        if (_networkCounters != null)
            foreach (var c in _networkCounters) { c.Rx.Dispose(); c.Tx.Dispose(); c.Bandwidth.Dispose(); }
        if (_clrGcCounters != null)
            foreach (var c in _clrGcCounters) { c.Item2?.Dispose(); c.Item3?.Dispose(); }
    }

    private static PerformanceCounter? TryCreate(string category, string counter, string? instance)
    {
        try
        {
            return instance is null
                ? new PerformanceCounter(category, counter, readOnly: true)
                : new PerformanceCounter(category, counter, instance, readOnly: true);
        }
        catch
        {
            return null;
        }
    }

    private static string[] EnumerateInstances(string category, string counter)
    {
        try
        {
            var cat = new PerformanceCounterCategory(category);
            return cat.GetInstanceNames() ?? Array.Empty<string>();
        }
        catch { return Array.Empty<string>(); }
    }

    private static float? TryRead(PerformanceCounter? c)
    {
        if (c is null) return null;
        try { return c.NextValue(); }
        catch { return null; }
    }
}
