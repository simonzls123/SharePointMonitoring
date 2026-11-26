using System.Text.Json;
using Monitoring.Domain.Aggregation;
using Monitoring.Domain.Collection;
using Monitoring.SqlCollector.Collectors;
using Monitoring.SqlCollector.Config;
using Monitoring.SqlCollector.Sql;

namespace Monitoring.SqlCollector;

/// <summary>
/// SQL 采集服务（设计文档 7.3 / 16）。远程只读 DMV，计算阻塞链、文件 I/O 延迟、Wait 增量，
/// 组装 TVP 批次直写 Monitoring DB。采集连接与写入连接完全分离；未配置时拒绝启动采集。
/// </summary>
public sealed class SqlCollectorService : BackgroundService
{
    private readonly SqlCollectorOptions _options;
    private readonly ILogger<SqlCollectorService> _logger;
    private readonly BlockingChainBuilder _blocking = new();
    private readonly FileIoLatencyCalculator _ioCalc = new();
    private readonly WaitDeltaCalculator _waitCalc = new();
    private readonly DeadlockParser _deadlockParser = new();
    private readonly TempDbCalculator _tempDb = new();

    private Dictionary<string, FileIoSample>? _ioPrev;
    private Dictionary<string, WaitStatsSample>? _waitPrev;
    private DateTime _lastDeadlockUtc = DateTime.MinValue;
    private long _cycle;
    private readonly Dictionary<string, (DateTime At, double Value)> _sqlPerfPrev = new(StringComparer.OrdinalIgnoreCase);

    // R4：Wait 五分钟窗口聚合（TopN + Other），窗口内只写一次。
    private readonly Dictionary<string, (long Tasks, long WaitMs, long SignalMs)> _waitAccum = new(StringComparer.OrdinalIgnoreCase);

    // ---- R1 三态远程配置（总 PRD v2 第 9 章）：与心跳解耦的独立轮询 ----
    private readonly object _remoteConfigLock = new();
    private Dictionary<string, string> _remoteOverrides = new(StringComparer.OrdinalIgnoreCase); // moduleKey → Inherit/Enabled/Disabled
    private long _appliedConfigVersion;
    private string RemoteConfigFile => Path.Combine(_options.SpoolDirectory, "..", "state", "remote-config.json");
    // AC-08：心跳返回的 ServerNode 与配置 SqlServerId 不一致 = 身份绑定冲突，阻止写入（spool 保留等待修复）。
    private volatile bool _identityValid = true;
    private DateTime _waitWindowStartUtc;
    // AC-14：Wait baseline 持久化（重启不归零、不丢采样间隔）。
    private string WaitBaselineFile => Path.Combine(_options.SpoolDirectory, "..", "state", "wait-baseline.json");
    // R4：备份历史 watermark（按 backup_finish 推进）。
    private DateTime? _lastBackupFinishUtc;
    // R4：备份幂等去重（同一次备份只插一次）。
    private readonly HashSet<string> _backupSeen = new(StringComparer.OrdinalIgnoreCase);
    // R1 Supervisor：每模块独立状态机 + 指数退避（总 PRD v2 第 8 章）。
    private readonly ModuleSupervisor _moduleSupervisor = new();

    // R2：spool 内存 FIFO（按文件名时间序），构造时枚举一次，写/删同步维护，补传不再全目录枚举（消除 O(n²)）。
    private readonly object _spoolQueueLock = new();
    // LinkedList：队首移除 O(1)（List.RemoveAt(0) 为 O(n)，10 万积压时退化，AC-16）。
    private readonly LinkedList<string> _spoolQueue = new();
    private int _quarantineCount;
    private long _quarantineBytes;
    private const int QuarantineWarnFileCount = 5000;
    private const long QuarantineWarnBytes = 2L * 1024 * 1024 * 1024;

    private void LoadSpoolQueue()
    {
        try
        {
            lock (_spoolQueueLock)
            {
                _spoolQueue.Clear();
                if (Directory.Exists(_options.SpoolDirectory))
                    foreach (var f in Directory.EnumerateFiles(_options.SpoolDirectory, "*.json")
                        .Where(f => !f.EndsWith(".reason.txt", StringComparison.OrdinalIgnoreCase)
                                    && !Path.GetFileName(f).StartsWith("quarantine", StringComparison.OrdinalIgnoreCase))
                        .OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                        _spoolQueue.AddLast(f);
            }
        }
        catch (Exception ex) { _logger.LogWarning(ex, "加载 spool 队列失败"); }
    }

    public SqlCollectorService(SqlCollectorOptions options, ILogger<SqlCollectorService> logger)
    {
        _options = options;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (string.IsNullOrWhiteSpace(_options.ConnectionString))
        {
            _logger.LogWarning("未配置被监控 SQL 的只读连接串，SqlCollector 不启动采集");
            return;
        }

        if (string.IsNullOrWhiteSpace(_options.MonitoringConnectionString))
        {
            _logger.LogError("未配置 Monitoring DB 写入连接串；为避免采集后无处可靠入库，SqlCollector 不启动");
            return;
        }

        // spool 目录自检（R0）：服务模式下必须用绝对路径；目录不可写则 fail-fast，避免静默丢批次。
        try
        {
            Directory.CreateDirectory(_options.SpoolDirectory);
            var probe = Path.Combine(_options.SpoolDirectory, $".probe-{Environment.ProcessId}.tmp");
            await File.WriteAllTextAsync(probe, "ok", stoppingToken);
            File.Delete(probe);
            EnsureSpoolDiskReserve(0);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "SqlCollector spool 目录不可用：{Dir} —— 必须可写且所在卷能保留 {MinFreeBytes} bytes，服务退出",
                _options.SpoolDirectory, _options.SpoolMinFreeBytes);
            return;
        }

        var executor = new SqlClientExecutor(_options.ConnectionString);
        var writer = new SqlCollectorStoredProcedureWriter(
            _options.MonitoringConnectionString,
            _options.EffectiveCollectorId,
            _options.WriteCommandTimeoutSeconds,
            _options.MaxUploadAttempts,
            _options.RequireSecureWriteTransport,
            _options.RequireIntegratedWriteSecurity,
            message => _logger.LogWarning("{Message}", message));

        // R4 三循环（总 PRD v2）：Core（60s 高频）| Diagnostics（300s 低频）| Writer（30s 补传）完全独立，
        // 高频采集不等低频诊断、不等 spool 补传；任一失败只影响自己。
        using var coreTimer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(10, _options.IntervalSeconds)));
        using var diagTimer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(30, _options.DiagnosticsIntervalSeconds)));
        LoadSpoolQueue();
        LoadPersistedRemoteConfig();
        LoadWaitBaseline();   // AC-14：恢复持久化 Wait baseline，重启后首采直接算增量
        var coreTask = CoreLoopAsync(executor, writer, coreTimer, stoppingToken);
        var diagTask = DiagnosticsLoopAsync(executor, writer, diagTimer, stoppingToken);
        var writerTask = WriterLoopAsync(writer, stoppingToken);
        var heartbeatTask = !string.IsNullOrWhiteSpace(_options.ControlToken)
            ? RunHeartbeatLoopAsync(stoppingToken)
            : Task.Delay(Timeout.InfiniteTimeSpan, stoppingToken);
        var configTask = !string.IsNullOrWhiteSpace(_options.ControlToken)
            ? RunConfigLoopAsync(stoppingToken)
            : Task.Delay(Timeout.InfiniteTimeSpan, stoppingToken);
        await Task.WhenAll(coreTask, diagTask, writerTask, heartbeatTask, configTask).ConfigureAwait(false);
    }

    /// <summary>高频 Core 循环：连接/活跃请求/文件IO/Wait/TempDB/死锁/容量（60s）。</summary>
    private async Task CoreLoopAsync(ISqlQueryExecutor executor, ISqlCollectorBatchWriter writer, PeriodicTimer timer, CancellationToken ct)
    {
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
        {
            try { await CollectCoreOnceAsync(executor, writer, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { _logger.LogError(ex, "SQL Core 采集失败，本轮跳过"); }
        }
    }

    /// <summary>低频 Diagnostics 循环：备份/TopSQL/索引健康/AG（默认 300s）。</summary>
    private async Task DiagnosticsLoopAsync(ISqlQueryExecutor executor, ISqlCollectorBatchWriter writer, PeriodicTimer timer, CancellationToken ct)
    {
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
        {
            try { await CollectDiagnosticsOnceAsync(executor, writer, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { _logger.LogError(ex, "SQL 诊断采集失败，本轮跳过"); }
        }
    }

    /// <summary>独立 Writer 循环：排空 spool 补传（默认 30s），不阻塞任何采集器。</summary>
    private async Task WriterLoopAsync(ISqlCollectorBatchWriter writer, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(10, _options.WriterFlushIntervalSeconds)));
        var cycle = 0L;
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
        {
            try { await FlushSpoolAsync(writer, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { _logger.LogError(ex, "SQL spool 补传失败，下轮重试"); }
            // PRD AC-16：每 60 轮自动重试 blocked/ 中的配置阻塞批次（修复后自动恢复，不进 quarantine）。
            if (++cycle % 60 == 0)
            {
                try { await RetryBlockedAsync(writer, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { }
                catch (Exception ex) { _logger.LogWarning(ex, "blocked/ 重试轮异常，下轮再试"); }
            }
        }
    }

    /// <summary>控制面心跳（R1-7）：上报在线状态与模块开关，校验绑定 SqlServerId；失败不影响采集。</summary>
    private async Task RunHeartbeatLoopAsync(CancellationToken ct)
    {
        using var http = new HttpClient();
        var baseUrl = _options.CenterBaseUrl.TrimEnd('/');
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var modules = AgentModuleCatalog.All.Values
                    .Where(d => d.AgentType == AgentModuleCatalog.SqlCollectorType)
                    .Select(def =>
                    {
                        var local = _options.IsModuleEnabled(def.ModuleKey);
                        var effective = ModuleEffectiveEnabled(def.ModuleKey);
                        // QueryPlan 依赖 TopSql：依赖未满足显示 Blocked，不得隐式开启（总 PRD v2 6.2）。
                        var blockedByDependency = def.ModuleKey == "QueryPlan" && !ModuleEffectiveEnabled("TopSql");
                        var snapshot = _moduleSupervisor.Snapshot(def.ModuleKey);
                        var state = blockedByDependency ? "Blocked"
                            : snapshot?.State.ToString() ?? (effective ? "Starting" : "Disabled");
                        return new
                        {
                            moduleKey = def.ModuleKey,
                            localEnabled = local,
                            allowRemoteOverride = _options.AllowRemoteOverride(def.ModuleKey),
                            remoteOverrideMode = CurrentRemoteMode(def.ModuleKey),
                            effectiveEnabled = effective && !blockedByDependency,
                            configSource = ModuleConfigSource(def.ModuleKey, local),
                            remoteControlState = ModuleRemoteControlState(def.ModuleKey),
                            runtimeState = state,
                            consecutiveFailures = snapshot?.ConsecutiveFailures ?? 0,
                            lastSuccessUtc = snapshot?.LastSuccessUtc,
                            nextAttemptUtc = snapshot?.NextAttemptUtc,
                            lastErrorCode = snapshot?.LastErrorCode
                        };
                    })
                    .ToArray();
                var body = System.Text.Json.JsonSerializer.Serialize(new
                {
                    agentId = _options.EffectiveCollectorId,
                    serverName = Environment.MachineName,
                    agentVersion = _options.AgentVersion,
                    serverRole = "SQL",
                    status = "Online",
                    spoolBytes = (long?)null,
                    spoolBatchCount = SpoolCount(),
                    appliedConfigVersion = _appliedConfigVersion,
                    modules
                });
                using var request = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/api/agents/heartbeat")
                {
                    Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
                };
                request.Headers.Add("X-Agent-Token", _options.ControlToken);
                using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
                var responseBody = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    using var doc = System.Text.Json.JsonDocument.Parse(responseBody);
                    var serverId = doc.RootElement.TryGetProperty("serverId", out var sid) ? sid.GetInt64() : 0;
                    if (serverId > 0 && _options.SqlServerId > 0 && serverId != _options.SqlServerId)
                    {
                        // AC-08：身份绑定冲突阻止采集（批次保留在 spool，修复后自动恢复）。
                        _identityValid = false;
                        _logger.LogError(
                            "心跳返回 ServerNode {ServerId} 与配置 SqlServerId={Configured} 不一致 —— 身份绑定冲突，已阻止写入（spool 保留）；请检查 agent_token 与 server_node 绑定（Grant-SqlCollector.ps1 -AgentTokenPlain）",
                            serverId, _options.SqlServerId);
                    }
                    else
                    {
                        if (serverId > 0 && _options.SqlServerId <= 0)
                        {
                            _options.SqlServerId = serverId;
                            _logger.LogInformation("SqlCollector 已按 Token 绑定 ServerNode {ServerId}", serverId);
                        }
                        _identityValid = true;
                    }
                }
                else
                {
                    _logger.LogWarning("心跳失败（{(int)response.StatusCode}）：{Body}", (int)response.StatusCode, responseBody);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "心跳上报失败，继续离线采集");
            }
            await Task.Delay(TimeSpan.FromSeconds(Math.Max(10, _options.HeartbeatIntervalSeconds)), ct).ConfigureAwait(false);
        }
    }

    // ================= R1 三态远程配置（总 PRD v2 第 9 章）=================

    /// <summary>生效开关 = 本地值 + 中心三态覆盖（LocalControlOnly/LocalLocked 时本地优先）。</summary>
    private bool ModuleEffectiveEnabled(string moduleKey)
    {
        var local = _options.IsModuleEnabled(moduleKey);
        if (!_options.RemoteConfiguration.Enabled) return local;        // LocalControlOnly
        if (!_options.AllowRemoteOverride(moduleKey)) return local;     // LocalLocked
        lock (_remoteConfigLock)
        {
            if (_remoteOverrides.TryGetValue(moduleKey, out var mode))
                return mode == "Enabled" || (mode == "Inherit" && local);
        }
        return local;                                                    // 无中心记录 = Inherit
    }

    private string CurrentRemoteMode(string moduleKey)
    {
        lock (_remoteConfigLock)
            return _remoteOverrides.TryGetValue(moduleKey, out var mode) ? mode : "Inherit";
    }

    private string ModuleConfigSource(string moduleKey, bool localEnabled)
    {
        if (!_options.RemoteConfiguration.Enabled) return "LocalControlOnly";
        if (!_options.AllowRemoteOverride(moduleKey)) return "LocalLocked";
        return CurrentRemoteMode(moduleKey) == "Inherit" ? "Local" : "Web";
    }

    /// <summary>PRD 6.3：远程通道关闭 = RemoteDisabled；本地禁止覆盖 = BlockedByLocalPolicy；否则可中心控制。</summary>
    private string ModuleRemoteControlState(string moduleKey)
    {
        if (!_options.RemoteConfiguration.Enabled) return "RemoteDisabled";
        if (!_options.AllowRemoteOverride(moduleKey)) return "BlockedByLocalPolicy";
        return "Available";
    }

    /// <summary>AC-07：最后有效配置持久化（state/remote-config.json），重启后恢复。</summary>
    private void LoadPersistedRemoteConfig()
    {
        try
        {
            if (!File.Exists(RemoteConfigFile)) return;
            using var doc = JsonDocument.Parse(File.ReadAllText(RemoteConfigFile));
            var root = doc.RootElement;
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (root.TryGetProperty("overrides", out var arr) && arr.ValueKind == JsonValueKind.Array)
                foreach (var m in arr.EnumerateArray())
                    if (m.TryGetProperty("key", out var k) && m.TryGetProperty("mode", out var md))
                        map[k.GetString()!] = md.GetString()!;
            lock (_remoteConfigLock)
            {
                _remoteOverrides = map;
                _appliedConfigVersion = root.TryGetProperty("version", out var v) ? v.GetInt64() : 0;
            }
            _logger.LogInformation("已从 {File} 恢复最后有效远程配置（版本 {Version}）", RemoteConfigFile, _appliedConfigVersion);
        }
        catch (Exception ex) { _logger.LogWarning(ex, "加载持久化远程配置失败，使用空配置"); }
    }

    private void PersistRemoteConfig()
    {
        try
        {
            Dictionary<string, string> snapshot;
            long version;
            lock (_remoteConfigLock)
            {
                snapshot = new Dictionary<string, string>(_remoteOverrides, StringComparer.OrdinalIgnoreCase);
                version = _appliedConfigVersion;
            }
            var payload = System.Text.Json.JsonSerializer.Serialize(new
            {
                version,
                overrides = snapshot.Select(kv => new { key = kv.Key, mode = kv.Value }).ToArray(),
                savedAtUtc = DateTime.UtcNow
            });
            var dir = Path.GetDirectoryName(RemoteConfigFile)!;
            Directory.CreateDirectory(dir);
            File.WriteAllText(RemoteConfigFile, payload);
        }
        catch (Exception ex) { _logger.LogWarning(ex, "持久化远程配置失败"); }
    }

    // ---- AC-14：Wait baseline 持久化与五分钟桶对齐（总 PRD v2 12.2）----

    /// <summary>把 UTC 时间向下对齐到 bucketSeconds 整数边界（五分钟对齐桶）。</summary>
    private static DateTime AlignToBucket(DateTime utc, int bucketSeconds)
        => new DateTime((utc.Ticks / TimeSpan.TicksPerSecond / bucketSeconds) * TimeSpan.TicksPerSecond * bucketSeconds, DateTimeKind.Utc);

    private void LoadWaitBaseline()
    {
        try
        {
            if (!File.Exists(WaitBaselineFile)) return;
            var json = File.ReadAllText(WaitBaselineFile, System.Text.Encoding.UTF8);
            var loaded = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, WaitStatsSample>>(json);
            if (loaded is { Count: > 0 })
            {
                _waitPrev = new Dictionary<string, WaitStatsSample>(loaded, StringComparer.OrdinalIgnoreCase);
                _logger.LogInformation("已从 {File} 恢复 Wait baseline（{Count} 个 wait_type）", WaitBaselineFile, _waitPrev.Count);
            }
        }
        catch (Exception ex) { _logger.LogWarning(ex, "加载 Wait baseline 失败，将重新建立基线"); }
    }

    private void PersistWaitBaseline()
    {
        try
        {
            if (_waitPrev is not { Count: > 0 }) return;
            var dir = Path.GetDirectoryName(WaitBaselineFile)!;
            Directory.CreateDirectory(dir);
            File.WriteAllText(WaitBaselineFile, System.Text.Json.JsonSerializer.Serialize(_waitPrev));
        }
        catch (Exception ex) { _logger.LogWarning(ex, "持久化 Wait baseline 失败"); }
    }

    /// <summary>配置轮询循环（默认 30s），与心跳（60s）解耦：一个失败不影响另一个（总 PRD v2 6.4）。</summary>
    private async Task RunConfigLoopAsync(CancellationToken ct)
    {
        using var http = new HttpClient();
        var baseUrl = _options.CenterBaseUrl.TrimEnd('/');
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, baseUrl + "/api/agents/config");
                request.Headers.Add("X-Agent-Token", _options.ControlToken);
                using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    using var doc = JsonDocument.Parse(body);
                    var root = doc.RootElement;
                    var desired = root.TryGetProperty("desiredConfigVersion", out var v) ? v.GetInt64() : 0;
                    var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    if (root.TryGetProperty("modules", out var arr) && arr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var m in arr.EnumerateArray())
                        {
                            var key = m.TryGetProperty("moduleKey", out var k) ? k.GetString() : null;
                            var mode = m.TryGetProperty("remoteOverrideMode", out var r) ? r.GetString() : null;
                            if (key != null && mode != null && AgentModuleCatalog.IsValidModuleKey(key))
                                map[key] = mode;
                        }
                    }
                    lock (_remoteConfigLock)
                    {
                        _remoteOverrides = map;
                        _appliedConfigVersion = desired;
                    }
                    PersistRemoteConfig();
                }
                else
                {
                    _logger.LogWarning("配置轮询失败（{(int)response.StatusCode}）：继续使用最后有效配置", (int)response.StatusCode);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "配置轮询异常，继续使用最后有效配置");
            }
            await Task.Delay(TimeSpan.FromSeconds(Math.Max(10, _options.RemoteConfiguration.PollIntervalSeconds)), ct)
                .ConfigureAwait(false);
        }
    }

    public async Task CollectOnceAsync(ISqlQueryExecutor executor, ISqlCollectorBatchWriter writer, CancellationToken ct)
    {
        // 兼容入口（测试用）：Core + Diagnostics 一次完成。
        await CollectCoreOnceAsync(executor, writer, ct).ConfigureAwait(false);
        await CollectDiagnosticsOnceAsync(executor, writer, ct).ConfigureAwait(false);
    }

    /// <summary>高频 Core 采集：连接/活跃请求/文件IO/Wait/TempDB/死锁/数据库容量。</summary>
    public async Task CollectCoreOnceAsync(ISqlQueryExecutor executor, ISqlCollectorBatchWriter writer, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var items = new List<object>();

        await TryCollectAsync("连接", async () =>
        {
            if (!ModuleEffectiveEnabled("Connections")) return;
            foreach (var r in await executor.QueryAsync(SqlQueries.Connections, _options.QueryTimeoutSeconds, ct))
                items.Add(Item("sql_connection", new
                {
                    collectTime = now, sqlServerId = _options.SqlServerId,
                    databaseName = Str(r, "database_name"), hostName = Str(r, "host_name"),
                    loginName = Str(r, "login_name"), programName = Str(r, "program_name"),
                    status = Str(r, "status"), connectionCount = Int(r, "connection_count")
                }));
        }, ct);

        await TryCollectAsync("SQL 实例容量", async () =>
        {
            if (!ModuleEffectiveEnabled("SqlPerformance")) return;
            var perf = (await executor.QueryAsync(SqlQueries.Performance, _options.QueryTimeoutSeconds, ct)).FirstOrDefault();
            if (perf == null) return;
            items.Add(Item("sql_perf", new
            {
                collectTime = now,
                sqlServerId = _options.SqlServerId,
                cpuPercent = NullableDouble(perf, "cpu_percent"),
                memoryUsedMb = NullableLong(perf, "memory_used_mb"),
                batchRequestsPerSec = Rate("batch", NullableDouble(perf, "batch_requests_raw"), now),
                transactionsPerSec = Rate("transactions", NullableDouble(perf, "transactions_raw"), now),
                compilationsPerSec = Rate("compilations", NullableDouble(perf, "compilations_raw"), now),
                recompilationsPerSec = Rate("recompilations", NullableDouble(perf, "recompilations_raw"), now),
                bufferCacheHitRatio = NullableDouble(perf, "buffer_cache_hit_ratio"),
                pageLifeExpectancySec = NullableLong(perf, "page_life_expectancy_sec"),
                userConnections = NullableLong(perf, "user_connections"),
                lockWaitsPerSec = Rate("lock_waits", NullableDouble(perf, "lock_waits_raw"), now),
                latchWaitsPerSec = Rate("latch_waits", NullableDouble(perf, "latch_waits_raw"), now),
                hostCpuPercent = NullableDouble(perf, "host_cpu_percent"),
                physicalMemoryMb = NullableLong(perf, "physical_memory_mb"),
                availablePhysicalMemoryMb = NullableLong(perf, "available_physical_memory_mb"),
                volumeMetricsJson = Str(perf, "volume_metrics_json")
            }));
        }, ct);

        await TryCollectAsync("活跃请求与阻塞", async () =>
        {
            if (!ModuleEffectiveEnabled("ActiveRequests")) return;
            var requestRows = await executor.QueryAsync(SqlQueries.ActiveRequests, _options.QueryTimeoutSeconds, ct);
            var sessions = requestRows
                .Select(r => new BlockingSession(Int(r, "session_id"), Int(r, "blocking_session_id"), Str(r, "database_name"),
                    Long(r, "wait_time"), Str(r, "wait_type"), Str(r, "host_name"), Str(r, "login_name"), Str(r, "program_name")))
                .ToList();
            var resByDb = requestRows
                .GroupBy(r => Str(r, "database_name") ?? "")
                .ToDictionary(g => g.Key, g => new
                {
                    Count = g.Count(),
                    Cpu = g.Sum(r => Long(r, "cpu_time")),
                    Elapsed = g.Sum(r => Long(r, "total_elapsed_time")),
                    Reads = g.Sum(r => Long(r, "reads") + Long(r, "logical_reads")),
                    Writes = g.Sum(r => Long(r, "writes"))
                });
            var byDb = _blocking.AggregateByDatabase(_blocking.BuildChains(sessions));
            var allDbs = new HashSet<string>(byDb.Select(b => b.DatabaseName ?? ""), StringComparer.OrdinalIgnoreCase);
            allDbs.UnionWith(resByDb.Keys);
            var blockByDb = byDb.ToDictionary(b => b.DatabaseName ?? "", b => b, StringComparer.OrdinalIgnoreCase);
            foreach (var dbName in allDbs.Where(n => !string.IsNullOrWhiteSpace(n)))
            {
                var res = resByDb.TryGetValue(dbName, out var rr) ? rr : null;
                DbBlockingSummary? blk = blockByDb.TryGetValue(dbName, out var bb) ? bb : null;
                items.Add(Item("sql_request", new
                {
                    collectTime = now, sqlServerId = _options.SqlServerId, databaseName = dbName,
                    activeRequests = res?.Count ?? 0,
                    blockedSessions = blk?.BlockedSessions ?? 0,
                    maxBlockingSeconds = blk.HasValue ? (int)(blk.Value.MaxBlockingMs / 1000) : 0,
                    totalCpuMs = res?.Cpu ?? 0L, totalElapsedMs = res?.Elapsed ?? 0L,
                    totalReads = res?.Reads ?? 0L, totalWrites = res?.Writes ?? 0L
                }));
            }
        }, ct);

        await TryCollectAsync("文件 I/O", async () =>
        {
            if (!ModuleEffectiveEnabled("FileIo")) return;
            var ioSamples = (await executor.QueryAsync(SqlQueries.FileIo, _options.QueryTimeoutSeconds, ct))
                .Select(r => new FileIoSample(Str(r, "database_name"), Str(r, "type_desc") ?? "ROWS", Str(r, "physical_name") ?? "",
                    Long(r, "num_of_reads"), Long(r, "io_stall_read_ms"), Long(r, "num_of_writes"), Long(r, "io_stall_write_ms"), Long(r, "size_on_disk_bytes")))
                .ToList();
            foreach (var io in _ioCalc.Compute(ioSamples, _ioPrev))
                items.Add(Item("sql_file_io", new
                {
                    collectTime = now, sqlServerId = _options.SqlServerId, databaseName = io.DatabaseName,
                    fileType = io.FileType == "LOG" ? "LOG" : "ROWS", physicalName = io.PhysicalName,
                    readLatencyMs = (decimal)io.ReadLatencyMs, writeLatencyMs = (decimal)io.WriteLatencyMs,
                    sizeOnDiskBytes = io.SizeOnDiskBytes
                }));
            _ioPrev = ioSamples.ToDictionary(s => s.PhysicalName);
        }, ct);

        await TryCollectAsync("Wait Stats", async () =>
        {
            if (!ModuleEffectiveEnabled("WaitStats")) return;
            var waitSamples = (await executor.QueryAsync(SqlQueries.WaitStats, _options.QueryTimeoutSeconds, ct))
                .Select(r => new WaitStatsSample(Str(r, "wait_type") ?? "", Long(r, "waiting_tasks_count"),
                    Long(r, "wait_time_ms"), Long(r, "signal_wait_time_ms")))
                .ToList();
            // 首次采样只建基线，不产生伪增量。
            if (_waitPrev == null)
            {
                _waitPrev = waitSamples.ToDictionary(s => s.WaitType, StringComparer.OrdinalIgnoreCase);
                _waitWindowStartUtc = AlignToBucket(now, Math.Max(60, _options.WaitWindowSeconds));
                PersistWaitBaseline();
                return;
            }
            foreach (var w in _waitCalc.ComputeDeltas(waitSamples, _waitPrev))
            {
                if (w.WaitTimeMsDelta <= 0 && w.WaitingTasksDelta <= 0) continue; // 零增量不入库（R4）
                if (!_waitAccum.TryGetValue(w.WaitType, out var acc))
                    _waitAccum[w.WaitType] = (w.WaitingTasksDelta, w.WaitTimeMsDelta, w.SignalWaitTimeMsDelta);
                else
                    _waitAccum[w.WaitType] = (acc.Tasks + w.WaitingTasksDelta, acc.WaitMs + w.WaitTimeMsDelta, acc.SignalMs + w.SignalWaitTimeMsDelta);
            }
            _waitPrev = waitSamples.ToDictionary(s => s.WaitType, StringComparer.OrdinalIgnoreCase);
            PersistWaitBaseline();   // AC-14：每次更新后落盘，进程重启不丢基线

            // 五分钟窗口关闭：只写一次 TopN + Other 合计（约 8,928 行/日/实例，R4）。
            if (_waitAccum.Count > 0 && (now - _waitWindowStartUtc).TotalSeconds >= Math.Max(60, _options.WaitWindowSeconds))
            {
                var topN = Math.Max(1, _options.WaitTopN);
                var ordered = _waitAccum.OrderByDescending(kv => kv.Value.WaitMs).ToList();
                var top = ordered.Take(topN);
                var other = ordered.Skip(topN).ToList();
                foreach (var kv in top)
                    items.Add(Item("sql_wait", new
                    {
                        bucketStart = _waitWindowStartUtc, sqlServerId = _options.SqlServerId, waitType = kv.Key,
                        waitingTasksDelta = kv.Value.Tasks, waitTimeMsDelta = kv.Value.WaitMs,
                        signalWaitTimeMsDelta = kv.Value.SignalMs
                    }));
                if (other.Count > 0)
                    items.Add(Item("sql_wait", new
                    {
                        bucketStart = _waitWindowStartUtc, sqlServerId = _options.SqlServerId, waitType = "Other",
                        waitingTasksDelta = other.Sum(o => o.Value.Tasks), waitTimeMsDelta = other.Sum(o => o.Value.WaitMs),
                        signalWaitTimeMsDelta = other.Sum(o => o.Value.SignalMs)
                    }));
                _waitAccum.Clear();
                _waitWindowStartUtc = AlignToBucket(now, Math.Max(60, _options.WaitWindowSeconds));
            }
        }, ct);

        await TryCollectAsync("TempDB", async () =>
        {
            if (!ModuleEffectiveEnabled("TempDb")) return;
            var tempRow = (await executor.QueryAsync(SqlQueries.TempDbUsage, _options.QueryTimeoutSeconds, ct)).FirstOrDefault();
            if (tempRow == null || Long(tempRow, "total_pages") <= 0) return;
            var u = _tempDb.Compute(
                Long(tempRow, "total_pages"), Long(tempRow, "unallocated_pages"),
                Long(tempRow, "version_store_pages"), Long(tempRow, "user_object_pages"),
                Long(tempRow, "internal_object_pages"));
            items.Add(Item("sql_tempdb", new
            {
                collectTime = now, sqlServerId = _options.SqlServerId,
                totalSizeBytes = u.TotalSizeBytes, usedBytes = u.UsedBytes, versionStoreBytes = u.VersionStoreBytes,
                userObjectsBytes = u.UserObjectsBytes, internalObjectsBytes = u.InternalObjectsBytes, usedPercent = u.UsedPercent
            }));
        }, ct);

        await TryCollectAsync("死锁", async () =>
        {
            if (!ModuleEffectiveEnabled("Deadlocks")) return;
            var accessibleDatabases = await GetAccessibleDatabasesAsync(executor, ct);
            if (accessibleDatabases.Count == 0) return;
            var dlRow = (await executor.QueryAsync(SqlQueries.Deadlocks, _options.QueryTimeoutSeconds, ct)).FirstOrDefault();
            var dlXml = Str(dlRow, "deadlock_xml");
            if (string.IsNullOrEmpty(dlXml)) return;

            var maxSeen = _lastDeadlockUtc;
            foreach (var d in _deadlockParser.Parse(dlXml).Where(d => d.EventTimeUtc > _lastDeadlockUtc))
            {
                if (d.EventTimeUtc > maxSeen) maxSeen = d.EventTimeUtc;
                if (string.IsNullOrWhiteSpace(d.DatabaseName)
                    || !accessibleDatabases.TryGetValue(d.DatabaseName, out var databaseName)) continue;
                items.Add(Item("sql_deadlock", new
                {
                    eventTime = d.EventTimeUtc, sqlServerId = _options.SqlServerId, databaseName,
                    victimProcess = d.VictimProcess, application = d.Application, hostName = d.HostName,
                    inputBuffer = d.InputBuffer
                }));
            }
            _lastDeadlockUtc = maxSeen;
        }, ct);

        if (_cycle % Math.Max(1, _options.BackupEveryNCycles) == 0)
        {
            await TryCollectAsync("备份历史", async () =>
            {
                if (!ModuleEffectiveEnabled("BackupHistory")) return;
                var lookback = DateTime.UtcNow.AddHours(-Math.Max(0, _options.BackupWatermarkLookbackHours));
                DateTime? maxSeen = null;
                foreach (var r in await executor.QueryAsync(SqlQueries.BackupHistory, _options.QueryTimeoutSeconds, ct))
                {
                    var dbName = Str(r, "database_name");
                    if (string.IsNullOrEmpty(dbName)) continue;
                    // R4：watermark 增量——只收最近 lookback 小时内且晚于已处理水位的备份，幂等去重防重插。
                    var finish = Dt(r, "backup_finish_date");
                    if (finish < lookback) continue;
                    if (_lastBackupFinishUtc.HasValue && finish <= _lastBackupFinishUtc.Value) continue;
                    var key = $"{_options.SqlServerId}|{dbName}|{finish:O}|{Str(r, "type") ?? "D"}|{Long(r, "backup_size")}";
                    // 幂等键：msdb 权威 backup_set_id（PRD 附录 A P0）优先；无 set_id 时退回自然键。
                    var setId = NullableLong(r, "backup_set_id");
                    if (setId.HasValue)
                        key = $"{_options.SqlServerId}|set:{setId}";
                    if (!_backupSeen.Add(key)) continue;
                    // AC-14 修复：水位不在循环内推进（查询按时间倒序，循环内推进导致同轮较旧备份全被跳过漏采）；
                    // 统一在循环结束后推进到本轮见过的最大 finish。
                    if (maxSeen is null || finish > maxSeen) maxSeen = finish;
                    items.Add(Item("sql_backup", new
                    {
                        sqlServerId = _options.SqlServerId, databaseName = dbName,
                        backupSetId = setId,
                        backupStart = Dt(r, "backup_start_date"), backupFinish = finish,
                        durationMinutes = Int(r, "duration_min"), type = Str(r, "type") ?? "D",
                        backupSize = Long(r, "backup_size"), compressedSize = NullableLong(r, "compressed_backup_size")
                    }));
                }
                if (maxSeen.HasValue) _lastBackupFinishUtc = maxSeen;
            }, ct);
        }

        await TryCollectAsync("数据库容量与日志使用率", async () =>
        {
            if (!ModuleEffectiveEnabled("DatabaseCapacity")) return;
            // R4：SQL_LOG_USAGE 数据源（总 PRD v2：tempdb 表不可替代）。sys.dm_db_log_space_usage 按可访问库返回。
            foreach (var r in await executor.QueryAsync(SqlQueries.LogUsage, _options.QueryTimeoutSeconds, ct))
                items.Add(Item("sql_database_log", new
                {
                    collectTime = now, sqlServerId = _options.SqlServerId, databaseName = Str(r, "database_name"),
                    logSizeBytes = Long(r, "log_size_bytes"), logUsedBytes = Long(r, "log_used_bytes"),
                    logUsedPercent = (decimal)ToDouble(r, "log_used_percent")
                }));
        }, ct);

        if (items.Count > 0)
            await PersistBatchAsync(writer, items, ct);
    }

    /// <summary>低频 Diagnostics 采集：备份/TopSQL/索引健康/AG，按各自周期；独立于 Core 循环。</summary>
    public async Task CollectDiagnosticsOnceAsync(ISqlQueryExecutor executor, ISqlCollectorBatchWriter writer, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var items = new List<object>();

        await TryCollectAsync("深度诊断", () => CollectDeepDiagnosticsAsync(executor, writer, items, now, ct), ct);
        _cycle++;

        if (items.Count > 0)
            await PersistBatchAsync(writer, items, ct);
    }

    /// <summary>Top SQL / 索引健康 / AG 副本（对标 DPA/SQL Monitor），按各自周期低频采集。</summary>
    private async Task CollectDeepDiagnosticsAsync(
        ISqlQueryExecutor executor,
        ISqlCollectorBatchWriter writer,
        List<object> items,
        DateTime now,
        CancellationToken ct)
    {
        // Top SQL（实例级，按 query_hash 聚合）
        if (_cycle % Math.Max(1, _options.TopQueryEveryNCycles) == 0)
        {
            await TryCollectAsync("Top SQL", async () =>
            {
                if (!ModuleEffectiveEnabled("TopSql")) return;
                foreach (var r in await executor.QueryAsync(SqlQueries.TopQueries(_options.TopQueryCount), _options.DeepQueryTimeoutSeconds, ct))
                {
                    items.Add(Item("sql_top_query", new
                    {
                        collectTime = now, sqlServerId = _options.SqlServerId,
                        queryHash = Str(r, "query_hash") ?? "", databaseName = Str(r, "database_name"),
                        executionCount = Long(r, "execution_count"),
                        totalWorkerTimeMs = Long(r, "total_worker_ms"), totalElapsedTimeMs = Long(r, "total_elapsed_ms"),
                        totalLogicalReads = Long(r, "total_logical_reads"), totalLogicalWrites = Long(r, "total_logical_writes"),
                        avgWorkerTimeMs = Long(r, "avg_worker_ms"), avgElapsedTimeMs = Long(r, "avg_elapsed_ms"),
                        sqlText = Str(r, "sql_text"), queryPlanXml = Truncate(Str(r, "query_plan"), 60000)
                    }));
                }
            }, ct);
            // Top SQL 是独立高频诊断，先落库；不能被后面的逐库碎片扫描拖到同一个批次。
            if (items.Count > 0)
            {
                await PersistBatchAsync(writer, items, ct);
                items.Clear();
            }
        }

        // 索引健康：缺失索引（实例级）+ 碎片/过期统计信息（按用户库 USE 切换）
        if (_cycle % Math.Max(1, _options.IndexHealthEveryNCycles) == 0)
        {
            if (ModuleEffectiveEnabled("IndexHealth"))
            {
                await TryCollectAsync("缺失索引", async () =>
                {
                    foreach (var r in await executor.QueryAsync(SqlQueries.MissingIndexes, _options.DeepQueryTimeoutSeconds, ct))
                        items.Add(IndexItem(now, "Missing", Str(r, "database_name"), Str(r, "object_name"), null,
                            (decimal)ToDouble(r, "improvement_measure"),
                            $"equality={Str(r, "equality_columns")};inequality={Str(r, "inequality_columns")};include={Str(r, "included_columns")}"));
                }, ct);

                foreach (var dbName in await GetUserDatabasesAsync(executor, ct))
                {
                    // 库级失败隔离：单库失败（权限/状态拒绝）只跳过该库，不触发 IndexHealth 模块退避，
                    // 不影响其他库与后续采集（PRD 故障隔离粒度 = 库；模块级失败才进 Supervisor 状态机）。
                    try
                    {
                        await TryCollectAsync($"数据库 {dbName} 索引碎片", async () =>
                        {
                            var prefix = $"USE {QuoteDb(dbName)};\n";
                            foreach (var r in await executor.QueryAsync(prefix + SqlQueries.IndexFragmentation, _options.DeepQueryTimeoutSeconds, ct))
                                items.Add(IndexItem(now, "Fragmented", dbName, Str(r, "object_name"), Str(r, "index_name"),
                                    (decimal)ToDouble(r, "fragmentation_pct"), $"page_count={Long(r, "page_count")}"));
                        }, ct);

                        await TryCollectAsync($"数据库 {dbName} 统计信息", async () =>
                        {
                            var prefix = $"USE {QuoteDb(dbName)};\n";
                            foreach (var r in await executor.QueryAsync(prefix + SqlQueries.StaleStats, _options.DeepQueryTimeoutSeconds, ct))
                                items.Add(IndexItem(now, "StaleStats", dbName, Str(r, "object_name"), Str(r, "stats_name"),
                                    Int(r, "days_since_update"), $"modifications={Long(r, "modification_counter")}"));
                        }, ct);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "数据库 {Db} 的索引健康采集失败（库级隔离，不影响其他库）", dbName);
                    }
                }
            }
        }

        // AlwaysOn AG 副本状态（实例级；无 AG 时查询返回空，安全）
        if (_cycle % Math.Max(1, _options.AgEveryNCycles) == 0)
        {
            await TryCollectAsync("AlwaysOn AG", async () =>
            {
                if (!ModuleEffectiveEnabled("AvailabilityGroup")) return;
                foreach (var r in await executor.QueryAsync(SqlQueries.AgReplicaStates, _options.QueryTimeoutSeconds, ct))
                {
                    items.Add(Item("sql_ag_replica", new
                    {
                        collectTime = now, sqlServerId = _options.SqlServerId,
                        agName = Str(r, "ag_name"), replicaServer = Str(r, "replica_server"), databaseName = Str(r, "database_name"),
                        role = Str(r, "role"), synchronizationState = Str(r, "sync_state"), synchronizationHealth = Str(r, "sync_health"),
                        sendQueueKb = Long(r, "send_queue_kb"), redoQueueKb = Long(r, "redo_queue_kb"),
                        estimatedDataLossSeconds = (int?)null
                    }));
                }
            }, ct, logAsDebug: true);
        }
    }

    private async Task<List<string>> GetUserDatabasesAsync(ISqlQueryExecutor executor, CancellationToken ct)
    {
        var list = new List<string>();
        try
        {
            foreach (var r in await executor.QueryAsync(SqlQueries.UserDatabases, _options.QueryTimeoutSeconds, ct))
            {
                var n = Str(r, "name");
                if (!string.IsNullOrEmpty(n)) list.Add(n!);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { _logger.LogWarning(ex, "获取有权访问的用户数据库清单失败，本轮跳过逐库诊断"); }
        return list;
    }

    private async Task<Dictionary<string, string>> GetAccessibleDatabasesAsync(ISqlQueryExecutor executor, CancellationToken ct)
    {
        // system_health 死锁 XML 的 currentdb 在真实 SQL Server 上通常是数字 database_id，
        // 测试/部分版本也可能给数据库名，所以同时建立 ID 和名称两种安全映射。
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in await executor.QueryAsync(SqlQueries.AccessibleDatabases, _options.QueryTimeoutSeconds, ct))
        {
            var name = Str(r, "name");
            if (string.IsNullOrWhiteSpace(name)) continue;
            map[name] = name;
            var databaseId = Int(r, "database_id");
            if (databaseId > 0) map[databaseId.ToString()] = name;
        }
        return map;
    }

    private async Task TryCollectAsync(
        string collectorName,
        Func<Task> action,
        CancellationToken ct,
        bool logAsDebug = false)
    {
        // R1 Supervisor：按采集器名称映射模块键，单模块独立状态机 + 指数退避；未知名称（如"深度诊断"）走裸执行。
        var moduleKey = collectorName switch
        {
            "连接" => "Connections",
            "活跃请求与阻塞" => "ActiveRequests",
            "文件 I/O" => "FileIo",
            "Wait Stats" => "WaitStats",
            "TempDB" => "TempDb",
            "死锁" => "Deadlocks",
            "数据库容量与日志使用率" => "DatabaseCapacity",
            "备份历史" => "BackupHistory",
            "Top SQL" => "TopSql",
            "缺失索引" => "IndexHealth",
            "AlwaysOn AG" => "AvailabilityGroup",
            _ => null
        };
        if (moduleKey != null)
        {
            await _moduleSupervisor.RunAsync(moduleKey, ModuleEffectiveEnabled(moduleKey),
                () => TryCollectCoreAsync(collectorName, action, ct, logAsDebug)).ConfigureAwait(false);
            return;
        }
        // 动态名称（"数据库 X 索引碎片"/"数据库 X 统计信息"）：库级子项，不走 IndexHealth 模块状态机——
        // 单库失败只跳过该库（库级故障隔离），不触发模块退避导致其他库被跳过（PRD 隔离粒度）。
        // 模块级失败（缺失索引/用户库枚举）才由 "缺失索引" 的 Supervisor 记录。
        try
        {
            await TryCollectCoreAsync(collectorName, action, ct, logAsDebug).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            // 裸执行（无 Supervisor 的步骤）：记录但不中断整个循环。
            _logger.LogWarning(ex, "{CollectorName} 采集失败（裸执行，本轮跳过）", collectorName);
        }
    }

    private async Task TryCollectCoreAsync(
        string collectorName,
        Func<Task> action,
        CancellationToken ct,
        bool logAsDebug)
    {
        try
        {
            await action();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // 记录后继续冒泡：Supervisor 负责分类（Failed/PermissionDenied）与指数退避（总 PRD v2 第 8 章）。
            if (logAsDebug)
                _logger.LogDebug(ex, "{CollectorName} 采集失败（将上报 Supervisor）", collectorName);
            else
                _logger.LogWarning(ex, "{CollectorName} 采集失败（将上报 Supervisor）", collectorName);
            throw;
        }
    }

    private object IndexItem(DateTime now, string kind, string? db, string? obj, string? idx, decimal metric, string? detail)
        => Item("sql_index_health", new
        {
            collectTime = now, sqlServerId = _options.SqlServerId, databaseName = db,
            kind, objectName = obj, indexName = idx, metric, detail
        });

    /// <summary>数据库名加方括号转义，拒绝含右括号的非法名防注入。</summary>
    private static string QuoteDb(string name)
        => name.Contains(']') ? "[invalid]" : "[" + name + "]";

    private static string? Truncate(string? s, int max) => s != null && s.Length > max ? s.Substring(0, max) : s;
    private static double ToDouble(IReadOnlyDictionary<string, object?> r, string k) => r.TryGetValue(k, out var v) && v != null && v != DBNull.Value ? Convert.ToDouble(v) : 0;
    private static double? NullableDouble(IReadOnlyDictionary<string, object?> r, string k)
        => r.TryGetValue(k, out var v) && v != null && v != DBNull.Value ? Convert.ToDouble(v) : null;

    private double? Rate(string key, double? raw, DateTime now)
    {
        if (!raw.HasValue) return null;
        var value = raw.Value;
        if (!_sqlPerfPrev.TryGetValue(key, out var previous))
        {
            _sqlPerfPrev[key] = (now, value);
            return null;
        }
        var elapsed = (now - previous.At).TotalSeconds;
        _sqlPerfPrev[key] = (now, value);
        if (elapsed <= 0 || value < previous.Value) return null;
        return Math.Round((value - previous.Value) / elapsed, 2);
    }

    /// <summary>直接 SQL 批量写入失败时可靠落本地 spool，监控库恢复后由下一周期补写。</summary>
    private async Task PersistBatchAsync(ISqlCollectorBatchWriter writer, List<object> items, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(new
        {
            batchId = $"SQL-{_options.SqlServerId}-{DateTime.UtcNow:yyyyMMddHHmmssfff}-{Guid.NewGuid():N}",
            collectorId = _options.EffectiveCollectorId,
            items
        });

        // R4 三循环：采集不再等待历史 spool 补传（WriterLoop 独立排空，30s 周期）。
        // 历史批次未排空时当前批次直接写库——批次相互独立，幂等键保证不重复，顺序不影响聚合正确性。
        var result = await writer.WriteAsync(json, ct);
        if (result.Delivered) return;
        if (result.FailureKind == SqlCollectorWriteFailureKind.Permanent)
        {
            WriteQuarantine(json, result.Detail ?? "批次格式被 SQL 直写通道永久拒绝");
            _logger.LogError("SQL 指标批次被永久拒绝并隔离：{Detail}", result.Detail);
            return;
        }

        WriteSpool(json);
        _logger.LogWarning("Monitoring DB 暂不可写，当前批次已进入本地 spool（{Kind}；待补传 {Count} 批）：{Detail}",
            result.FailureKind, SpoolCount(), result.Detail);
    }

    /// <returns>true 表示历史队列已排空，可以直接提交当前批次。</returns>
    private async Task<bool> FlushSpoolAsync(ISqlCollectorBatchWriter writer, CancellationToken ct)
    {
        if (!Directory.Exists(_options.SpoolDirectory)) return true;
        if (!_identityValid)
        {
            // AC-08：身份不一致期间不发送任何批次（spool 保留，修复后自动恢复）。
            return false;
        }
        while (true)
        {
            string? file;
            lock (_spoolQueueLock)
                file = _spoolQueue.Count > 0 ? _spoolQueue.First!.Value : null;
            if (file == null) return true;
            if (!File.Exists(file))
            {
                lock (_spoolQueueLock) _spoolQueue.RemoveFirst();
                continue;
            }

            string json;
            try
            {
                json = await File.ReadAllTextAsync(file, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                MoveSpoolToQuarantine(file, $"读取失败：{ex.Message}");
                lock (_spoolQueueLock) _spoolQueue.RemoveFirst();
                continue;
            }

            var result = await writer.WriteAsync(json, ct);
            if (result.Delivered)
            {
                try { File.Delete(file); }
                catch (IOException ex)
                {
                    _logger.LogWarning(ex, "已入库但无法删除 spool 文件 {File}；批次 ID 幂等，不会重复插入", file);
                }
                lock (_spoolQueueLock) _spoolQueue.RemoveFirst();
                continue;
            }
            if (result.FailureKind == SqlCollectorWriteFailureKind.Permanent)
            {
                // 确定性毒批（51070-51079）进 quarantine：永久坏数据不占队头，隔离后后续批次继续。
                MoveSpoolToQuarantine(file, result.Detail ?? "永久坏批次");
                lock (_spoolQueueLock) _spoolQueue.RemoveFirst();
                continue;
            }
            if (result.FailureKind == SqlCollectorWriteFailureKind.BlockedConfiguration)
            {
                // PRD AC-16：配置错误（环境/权限/版本）进入 BlockedConfiguration，不进 quarantine。
                // 出队避免头阻塞 → 移到 spool/blocked/ 保留文件 → 高优先级告警 → 定期自动重试，修复后自动恢复。
                MoveSpoolToBlocked(file, result.Detail ?? "写路径被阻塞");
                _logger.LogError("SqlCollector 写路径被阻塞（BlockedConfiguration）：{Detail} —— 批次移至 blocked/ 等待自动重试（检查 Monitoring DB 权限/存储过程/CollectorId 绑定）", result.Detail);
                lock (_spoolQueueLock) _spoolQueue.RemoveFirst();
                continue;
            }

            return false; // Transient：保留队头，下次继续重试
        }
    }

    private void WriteSpool(string json)
    {
        try
        {
            Directory.CreateDirectory(_options.SpoolDirectory);
            EnsureSpoolDiskReserve(json.Length * sizeof(char));
            var file = Path.Combine(_options.SpoolDirectory, $"{DateTime.UtcNow:yyyyMMddHHmmssfff}-{Guid.NewGuid():N}.batch.json");
            var temp = file + ".tmp";
            File.WriteAllText(temp, json);
            File.Move(temp, file);
            lock (_spoolQueueLock) _spoolQueue.AddLast(file);
        }
        catch (Exception ex) { _logger.LogError(ex, "写入 SQL spool 失败，当前指标批次未持久化"); }
    }

    private void WriteQuarantine(string json, string reason)
    {
        try
        {
            var directory = Path.Combine(_options.SpoolDirectory, "quarantine");
            Directory.CreateDirectory(directory);
            var file = Path.Combine(directory, $"{DateTime.UtcNow:yyyyMMddHHmmssfff}-{Guid.NewGuid():N}.bad.json");
            File.WriteAllText(file, json);
            File.WriteAllText(file + ".reason.txt", reason);
            _quarantineCount++;
            _quarantineBytes += System.Text.Encoding.UTF8.GetByteCount(json);
            WarnIfQuarantineLarge();
        }
        catch (Exception ex) { _logger.LogError(ex, "隔离 SQL 指标坏批次失败"); }
    }

    private void MoveSpoolToBlocked(string file, string reason)
    {
        try
        {
            var directory = Path.Combine(_options.SpoolDirectory, "blocked");
            Directory.CreateDirectory(directory);
            var dest = Path.Combine(directory, Path.GetFileName(file));
            if (File.Exists(dest)) File.Delete(dest);
            File.Move(file, dest);
            File.WriteAllText(dest + ".reason.txt", reason);
        }
        catch (Exception ex) { _logger.LogError(ex, "移动批次到 blocked/ 失败：{File}", file); }
    }

    /// <summary>定期重试 blocked/ 中的批次（PRD AC-16：修复后自动恢复）。</summary>
    private async Task RetryBlockedAsync(ISqlCollectorBatchWriter writer, CancellationToken ct)
    {
        var dir = Path.Combine(_options.SpoolDirectory, "blocked");
        if (!Directory.Exists(dir)) return;
        string[] files;
        try { files = Directory.EnumerateFiles(dir, "*.json").ToArray(); }
        catch (Exception ex) { _logger.LogWarning(ex, "扫描 blocked/ 失败"); return; }
        foreach (var file in files)
        {
            string json;
            try { json = await File.ReadAllTextAsync(file, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { _logger.LogWarning(ex, "读取 blocked 批次失败 {File}", file); continue; }
            var result = await writer.WriteAsync(json, ct).ConfigureAwait(false);
            if (result.Delivered)
            {
                try { File.Delete(file); File.Delete(file + ".reason.txt"); }
                catch (Exception ex) { _logger.LogWarning(ex, "blocked 批次已入库但清理失败 {File}", file); }
                _logger.LogInformation("blocked/ 批次恢复入库：{File}", file);
            }
        }
    }

    /// <summary>quarantine 容量告警（R2）：达到阈值只告警，不自动删除（总 PRD v2 10.3）。</summary>
    private void WarnIfQuarantineLarge()
    {
        if (_quarantineCount >= QuarantineWarnFileCount || _quarantineBytes >= QuarantineWarnBytes)
            _logger.LogError("SqlCollector quarantine 容量告警：{Count} 个文件 / {Bytes} bytes —— 请管理员导出处置，quarantine 不会自动删除",
                _quarantineCount, _quarantineBytes);
    }

    private void MoveSpoolToQuarantine(string file, string reason)
    {
        try
        {
            var directory = Path.Combine(_options.SpoolDirectory, "quarantine");
            Directory.CreateDirectory(directory);
            var destination = Path.Combine(directory, Path.GetFileNameWithoutExtension(file) + $"-{Guid.NewGuid():N}.bad.json");
            File.Move(file, destination);
            File.WriteAllText(destination + ".reason.txt", reason);
        }
        catch (Exception ex) { _logger.LogError(ex, "移动 SQL spool 坏批次失败：{File}", file); }
    }

    private void EnsureSpoolDiskReserve(long incomingBytes)
    {
        if (_options.SpoolMinFreeBytes <= 0) return;
        var path = Path.GetFullPath(_options.SpoolDirectory);
        var root = Path.GetPathRoot(path) ?? throw new IOException($"无法确定 spool 所在卷：{path}");
        var available = new DriveInfo(root).AvailableFreeSpace;
        if (available < incomingBytes || available - incomingBytes < _options.SpoolMinFreeBytes)
            throw new IOException($"spool 磁盘余量不足：可用 {available} bytes，必须保留 {_options.SpoolMinFreeBytes} bytes");
    }

    private int SpoolCount()
    {
        lock (_spoolQueueLock) return _spoolQueue.Count;
    }

    private static object Item(string type, object payload) => new { type, payload };
    private static string? Str(IReadOnlyDictionary<string, object?>? r, string k) => r != null && r.TryGetValue(k, out var v) && v != null ? v.ToString() : null;
    private static int Int(IReadOnlyDictionary<string, object?> r, string k) => r.TryGetValue(k, out var v) && v != null && v != DBNull.Value ? Convert.ToInt32(v) : 0;
    private static long Long(IReadOnlyDictionary<string, object?> r, string k) => r.TryGetValue(k, out var v) && v != null && v != DBNull.Value ? Convert.ToInt64(v) : 0;
    private static long? NullableLong(IReadOnlyDictionary<string, object?> r, string k) => r.TryGetValue(k, out var v) && v != null && v != DBNull.Value ? Convert.ToInt64(v) : null;
    private static DateTime Dt(IReadOnlyDictionary<string, object?> r, string k) => r.TryGetValue(k, out var v) && v is DateTime dt ? dt : DateTime.UtcNow;
}
