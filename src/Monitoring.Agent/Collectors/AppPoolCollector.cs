using System.Runtime.Versioning;
using System.ServiceProcess;
using System.Diagnostics.Eventing.Reader;
using System.Text.RegularExpressions;

namespace Monitoring.Agent.Collectors;

/// <summary>应用池状态记录(对应设计文档 7.1.7)。R3：回收按原因分类（WAS 事件）。</summary>
public sealed class AppPoolStatus
{
    public string Name { get; set; } = string.Empty;
    public string State { get; set; } = string.Empty; // Started/Stopped/Stopping/Starting
    public int? ProcessId { get; set; }
    public DateTime? LastRecycleUtc { get; set; }
    public int UnplannedRecycleCount24h { get; set; }
    /// <summary>最近 24h 非计划回收原因统计（如 MemoryLimit/Timeout/Crash）。</summary>
    public Dictionary<string, int>? RecycleReasons24h { get; set; }
}

/// <summary>
/// IIS 应用池状态采集(设计文档 7.1.7)。
/// 通过调用 appcmd.exe 实现(避免直接引用 Microsoft.Web.Administration,使代码可在无 IIS 的开发环境编译)。
/// 在真实 IIS 服务器上,Agent 调用 %windir%\system32\inetsrv\appcmd.exe list apppools。
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class AppPoolCollector
{
    private static readonly Regex AppCmdLine = new(
        @"^APPPOOL\s+""(?<name>[^""]+)""\s+\(MgdVersion:(?<v>[^,]*),MgdMode:(?<m>[^,]*),state:(?<state>\w+)",
        RegexOptions.Compiled);

    /// <summary>用 appcmd 列出应用池。在非 IIS 环境返回空。</summary>
    public IReadOnlyList<AppPoolStatus> Collect(string? appcmdPath = null)
    {
        var path = appcmdPath ?? Environment.ExpandEnvironmentVariables(@"%windir%\system32\inetsrv\appcmd.exe");
        if (!File.Exists(path)) return Array.Empty<AppPoolStatus>();

        var result = new List<AppPoolStatus>();
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo(path, "list apppools")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var proc = System.Diagnostics.Process.Start(psi);
            if (proc == null) return result;
            proc.WaitForExit(15000);
            foreach (var line in proc.StandardOutput.ReadToEnd().Split('\n'))
            {
                var m = AppCmdLine.Match(line.Trim());
                if (m.Success)
                {
                    result.Add(new AppPoolStatus { Name = m.Groups["name"].Value, State = m.Groups["state"].Value });
                }
            }
        }
        catch { /* 无 IIS 或权限不足:返回空,不抛 */ }

        // R3：回收原因分类（WAS Application 事件，24h 窗口）。
        try { AttachRecycleInfo(result); }
        catch { /* 事件日志权限不足时保持计数为 0 */ }
        return result;
    }

    // WAS 事件 ID → 原因（IIS 8+）。计划内（配置变更/管理员手动/空闲/定时）不计入"非计划"。
    private static readonly Dictionary<int, (string Reason, bool Unplanned)> WasRecycleEvents = new()
    {
        [5013] = ("Crash", true),              // 工作进程崩溃
        [5014] = ("Crash", true),              // 工作进程崩溃（RapidFail）
        [5076] = ("MemoryLimit", true),        // 私有字节内存限制回收
        [5077] = ("MemoryLimit", true),        // 虚拟内存限制回收
        [5078] = ("Timeout", true),            // 超过允许运行时间
        [5079] = ("ConfigChange", false),      // 配置变更（计划内）
        [5080] = ("Administrator", false),     // 管理员手动回收（计划内）
        [5081] = ("IdleTimeout", false),       // 空闲超时（计划内）
        [5082] = ("OverlappingDisabled", false),// 禁用重叠回收（计划内）
        [5083] = ("InvalidConfig", true),      // 配置无效
        [5084] = ("RapidFail", true),          // 快速失败保护
        [5085] = ("RapidFail", true),          // 快速失败保护
    };

    private static readonly Regex WasPoolName = new(
        @"application\s+pool\s+'(?<name>[^']+)'", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>读取最近 24h WAS 回收事件，按池名归类原因（非计划 vs 计划内）。</summary>
    internal static void AttachRecycleInfo(List<AppPoolStatus> pools)
    {
        if (pools.Count == 0) return;
        var byName = pools.ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);
        var sinceUtc = DateTime.UtcNow.AddHours(-24);
        // 只向事件服务查询最近 24h 的 WAS 事件，避免每次状态采集都枚举整个 Application 日志。
        var query = $"*[System[Provider[@Name='WAS'] and TimeCreated[@SystemTime >= '{sinceUtc:yyyy-MM-ddTHH:mm:ss.fffZ}']]]";
        using var reader = new EventLogReader(new EventLogQuery("Application", PathType.LogName, query));
        EventRecord? record;
        while ((record = reader.ReadEvent()) != null)
        {
            using (record)
            {
                if (!WasRecycleEvents.TryGetValue(record.Id, out var info)) continue;
                var message = record.FormatDescription() ?? string.Empty;
                var match = WasPoolName.Match(message);
                var poolName = match.Success ? match.Groups["name"].Value : null;
                if (poolName == null || !byName.TryGetValue(poolName, out var pool)) continue;

                if (info.Unplanned)
                {
                    pool.UnplannedRecycleCount24h++;
                    pool.RecycleReasons24h ??= new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    pool.RecycleReasons24h[info.Reason] = pool.RecycleReasons24h.GetValueOrDefault(info.Reason) + 1;
                    var eventUtc = (record.TimeCreated ?? DateTime.UtcNow).ToUniversalTime();
                    if (pool.LastRecycleUtc == null || eventUtc > pool.LastRecycleUtc.Value)
                        pool.LastRecycleUtc = eventUtc;
                }
            }
        }
    }

    /// <summary>解析单行 appcmd 输出(便于测试)。</summary>
    internal static AppPoolStatus? ParseLine(string line)
    {
        var m = AppCmdLine.Match(line.Trim());
        return m.Success ? new AppPoolStatus { Name = m.Groups["name"].Value, State = m.Groups["state"].Value } : null;
    }
}

/// <summary>Windows 服务状态记录(设计文档 7.4)。</summary>
public sealed class ServiceStatus
{
    public string ServiceName { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public DateTime CollectTimeUtc { get; set; }
}

/// <summary>
/// 关键 Windows 服务状态采集(设计文档 7.4 服务状态)。
/// 检测 SharePoint Timer、Search、IIS Admin、World Wide Web Publishing Service 等。
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ServiceStatusCollector
{
    /// <summary>默认监控的关键服务。</summary>
    public static readonly string[] DefaultServices = new[]
    {
        "SPTimerV4",            // SharePoint Timer
        "OSearch16",            // SharePoint Search Service
        "W3SVC",                // World Wide Web Publishing
        "IISADMIN",             // IIS Admin
        "MSSQLSERVER",          // SQL Server
        "AppFabricCachingService", // Distributed Cache
    };

    public IReadOnlyList<ServiceStatus> Collect(IEnumerable<string>? services = null)
    {
        var names = services ?? DefaultServices;
        var now = DateTime.UtcNow;
        var result = new List<ServiceStatus>();
        foreach (var name in names)
        {
            try
            {
                using var sc = new ServiceController(name);
                var st = sc.Status.ToString();
                result.Add(new ServiceStatus
                {
                    ServiceName = name,
                    DisplayName = sc.DisplayName,
                    Status = st,
                    CollectTimeUtc = now
                });
            }
            catch (InvalidOperationException)
            {
                // 服务不存在:记录 NotInstalled
                result.Add(new ServiceStatus
                {
                    ServiceName = name,
                    DisplayName = name,
                    Status = "NotInstalled",
                    CollectTimeUtc = now
                });
            }
            catch { /* 权限不足等,跳过 */ }
        }
        return result;
    }
}
