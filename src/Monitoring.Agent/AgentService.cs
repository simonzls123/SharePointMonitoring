using System.Net;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Monitoring.Agent.Collectors;
using Monitoring.Agent.Config;
using Monitoring.Agent.Storage;
using Monitoring.Agent.Upload;
using Monitoring.Agent.Runtime;
using Monitoring.Domain.Collection;
using Monitoring.Domain.Models;

namespace Monitoring.Agent;

/// <summary>
/// WFE/App Agent 后台服务。首次启动必须用心跳把 Token/AgentId 绑定到中心 ServerNode；
/// 后续中心短暂不可用时可使用已持久化身份继续采集并写本地 queue。
/// </summary>
public sealed class AgentService : BackgroundService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private readonly AgentOptions _options;
    private readonly ILogger<AgentService> _logger;
    private readonly IAgentResourceGovernor _resourceGovernor;
    private readonly AgentStorageLayout _storage;
    private readonly long _expectedServerId;

    // AC-08：运行期身份冲突时保持控制核心在线（心跳/配置轮询/Writer 继续），仅停止采集并上报冲突。
    private volatile string? _identityBlockReason;
    private bool IdentityBlocked => _identityBlockReason != null;

    /// <summary>
    /// 身份阻塞原因在心跳里回传，必须**有界**：
    /// 中心契约 IdentityBlockReason 上限 2000；一旦超限，心跳会被 400 拒绝，
    /// 而清除阻塞原因的唯一路径又是“心跳成功” —— 会形成永久死锁（现场实测：采集停摆 1 天）。
    /// 这里统一截断，保证任何长度的底层错误都不会把心跳打死。
    /// </summary>
    private const int IdentityBlockReasonMaxLength = 800;

    /// <summary>截断自由文本，避免把整段响应体/堆栈塞进契约字段。</summary>
    private static string Truncate(string? text, int max)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        return text.Length <= max ? text : text[..max] + "…（已截断）";
    }
    private readonly string _cursorFile;
    private readonly string _evtCursorFile;
    private readonly string _ulsCursorFile;
    private readonly AgentLogTelemetry _logTelemetry = new();
    private LocalSpoolStore? _spool;

    // ---- R1 模块化控制（总 PRD v2 第 5/6 章）----
    private readonly object _remoteConfigLock = new();
    private Dictionary<string, string> _remoteOverrides = new(StringComparer.OrdinalIgnoreCase); // moduleKey → Inherit/Enabled/Disabled
    private long _appliedConfigVersion;
    private DateTime _nextConfigPollUtc = DateTime.MinValue;
    // ---- R1 Supervisor（总 PRD v2 第 8 章）：每模块独立状态机 + 指数退避 ----
    private readonly Monitoring.Domain.Collection.ModuleSupervisor _moduleSupervisor = new();

    public AgentService(
        AgentOptions options,
        ILogger<AgentService> logger,
        IAgentResourceGovernor resourceGovernor)
    {
        _options = options;
        _logger = logger;
        _resourceGovernor = resourceGovernor;
        _expectedServerId = options.ServerId;
        _storage = AgentStorageLayout.Initialize(options.SpoolDirectory,
            message => logger.LogWarning("{Message}", message));
        _options.SpoolDirectory = _storage.RootDirectory;
        _cursorFile = _storage.IisCursorFile;
        _evtCursorFile = _storage.EventCursorFile;
        _ulsCursorFile = _storage.UlsCursorFile;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        ValidateOptions();
        if (_options.Token == "demo-agent-token")
            _logger.LogWarning("当前使用演示 Token（demo-agent-token），生产环境必须为每个 Agent 配置专属 Token");

        using var http = new HttpClient();
        // 首启绑定：中心不可达且无缓存身份时退避重试，绝不退出 Host（避免服务重启风暴；总 PRD v2 解耦要求）。
        // 身份被明确拒绝（token 无效/AgentId 未注册）属于配置错误，立即失败暴露问题。
        PersistedAgentIdentity identity;
        while (true)
        {
            try
            {
                identity = await ResolveIdentityAsync(http, stoppingToken).ConfigureAwait(false);
                break;
            }
            catch (AgentIdentityException) { throw; }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                _logger.LogError(ex, "首次启动无法连接中心绑定 ServerNode，{Delay}s 后重试",
                    Math.Max(5, _options.HeartbeatIntervalSeconds));
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(5, _options.HeartbeatIntervalSeconds)), stoppingToken)
                    .ConfigureAwait(false);
            }
        }
        _options.ServerId = identity.ServerId;
        LoadPersistedRemoteConfig();

        var spool = new LocalSpoolStore(
            _storage.QueueDirectory,
            _options.SpoolMaxFiles,
            _options.SpoolMaxBytes,
            _storage.QuarantineDirectory,
            message => _logger.LogError("{Message}", message),
            _options.SpoolMinFreeBytes);
        _spool = spool;
        var sqlTransport = UsesSqlTransport();
        IUploadClient deliveryClient = sqlTransport
            ? new SqlStoredProcedureUploadClient(
                _options.SqlConnectionString!,
                _options.AgentId,
                _options.SqlCommandTimeoutSeconds,
                _options.UploadMaxAttempts,
                _options.RequireSecureSqlTransport,
                _options.RequireIntegratedSqlSecurity,
                message => _logger.LogWarning("{Message}", message))
            : new HttpUploadClient(http, _options.CenterBaseUrl, _options.Token,
                timeoutSeconds: _options.UploadTimeoutSeconds,
                maxAttempts: _options.UploadMaxAttempts,
                log: message => _logger.LogWarning("{Message}", message));
        var uploader = new BatchUploader(
            deliveryClient,
            spool,
            message => _logger.LogWarning("{Message}", message),
            recoveryBatchesBeforeLive: 0,
            offlineRetrySeconds: _options.UploadOfflineRetrySeconds,
            spoolBeforeDelivery: sqlTransport);

        await FetchSitesFromCenterAsync(http, stoppingToken).ConfigureAwait(false);
        var resolver = new SiteResolver(LoadSites());
        var iisCollector = new IisLogCollector(resolver, uploader, _options);
        var ulsCollector = new UlsLogCollector(_options.UlsLevels);
        var iisCursors = LoadCursors<IisLogCursor>(_cursorFile);
        var evtCursors = LoadCursors<EventLogCursor>(_evtCursorFile);
        var ulsCursors = LoadCursors<UlsLogCursor>(_ulsCursorFile);

        PerfCounterCollector? perf = null;
        try
        {
            if (ModuleEffectiveEnabled("Performance") && OperatingSystem.IsWindows())
            {
                try { perf = new PerfCounterCollector(); perf.Prime(); }
                catch (Exception ex) { _logger.LogWarning(ex, "PerfCounter 初始化失败"); }
            }

            _logger.LogInformation(
                "AgentService 启动: AgentId={AgentId}, ServerId={ServerId}, Transport={Transport}, DataRoot={DataRoot}, IIS={IisDir}, ULS={UlsDir}, PerfCounter={Perf}; 日志先入本地可靠队列，SQL Writer 连续批量排空，无每轮/每分钟吞吐上限",
                _options.AgentId, _options.ServerId, _options.IngestTransport, _storage.RootDirectory,
                _options.IisLogDirectory, _options.UlsLogDirectory, ModuleEffectiveEnabled("Performance"));

            using var loopsCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            var logTask = RunLogLoopAsync(
                iisCollector, ulsCollector, iisCursors, ulsCursors, uploader, spool, sqlTransport, loopsCts.Token);
            var systemTask = RunSystemLoopAsync(
                http, perf, evtCursors, uploader, loopsCts.Token);
            var deliveryTask = sqlTransport
                ? RunDeliveryLoopAsync(uploader, spool, loopsCts.Token)
                : Task.Delay(Timeout.InfiniteTimeSpan, loopsCts.Token);
            var configTask = RunConfigLoopAsync(http, loopsCts.Token);
            var processActivityTask = sqlTransport
                ? Task.Run(() => new ProcessActivity.ProcessActivityLoop(_options, _logger, _moduleSupervisor,
                    key => !IdentityBlocked && ModuleEffectiveEnabled(key),
                    () => _resourceGovernor.ShouldDeferNonCriticalCollection).RunAsync(loopsCts.Token), loopsCts.Token)
                : Task.Delay(Timeout.InfiniteTimeSpan, loopsCts.Token);

            var completed = await Task.WhenAny(logTask, systemTask, deliveryTask, configTask, processActivityTask).ConfigureAwait(false);
            if (!stoppingToken.IsCancellationRequested && completed.IsCompletedSuccessfully)
                _logger.LogError("Agent 后台循环意外提前结束，正在停止另一个循环");
            loopsCts.Cancel();
            try
            {
                await Task.WhenAll(logTask, systemTask, deliveryTask, configTask, processActivityTask).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        }
        finally
        {
            SaveCursors(_cursorFile, iisCursors);
            SaveCursors(_evtCursorFile, evtCursors);
            SaveCursors(_ulsCursorFile, ulsCursors);
            if (OperatingSystem.IsWindows()) perf?.Dispose();
        }
    }

    private async Task RunSystemLoopAsync(
        HttpClient http,
        PerfCounterCollector? perf,
        Dictionary<string, EventLogCursor> evtCursors,
        BatchUploader uploader,
        CancellationToken ct)
    {
        var nextHeartbeat = DateTime.UtcNow.AddSeconds(_options.HeartbeatIntervalSeconds);
        var nextMetrics = DateTime.MinValue;
        var nextState = DateTime.MinValue;

        while (!ct.IsCancellationRequested)
        {
            var now = DateTime.UtcNow;
            if (now >= nextHeartbeat)
            {
                await SafeStep("Heartbeat", () => SendHeartbeatAsync(http, ct)).ConfigureAwait(false);
                nextHeartbeat = DateTime.UtcNow.AddSeconds(_options.HeartbeatIntervalSeconds);
            }

            if (now >= nextMetrics)
            {
                if (OperatingSystem.IsWindows() && !IdentityBlocked && !_resourceGovernor.ShouldDeferNonCriticalCollection)
                {
                    await CollectWindowsMetricsAsync(perf, evtCursors, uploader, ct).ConfigureAwait(false);
                }
                nextMetrics = DateTime.UtcNow.AddSeconds(_options.CollectIntervalSeconds);
            }

            if (now >= nextState)
            {
                if (OperatingSystem.IsWindows() && !IdentityBlocked && !_resourceGovernor.ShouldDeferNonCriticalCollection)
                    await CollectWindowsStateAsync(uploader, ct).ConfigureAwait(false);
                nextState = DateTime.UtcNow.AddSeconds(_options.StateCollectionIntervalSeconds);
            }

            var nextDue = new[] { nextHeartbeat, nextMetrics, nextState }.Min();
            var delay = nextDue - DateTime.UtcNow;
            if (delay < TimeSpan.FromMilliseconds(250)) delay = TimeSpan.FromMilliseconds(250);
            await Task.Delay(delay, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// SQL 数据面独立排空循环。采集线程只负责可靠落盘；本循环按批调用 TVP 存储过程，
    /// 有积压时不等待连续处理，空队列或中心冷却时才短暂让出 CPU。
    /// </summary>
    private async Task RunDeliveryLoopAsync(BatchUploader uploader, LocalSpoolStore spool, CancellationToken ct)
    {
        _logger.LogInformation("SQL Writer 启动：待处理 {Count} 批/{Bytes} bytes", spool.Count, spool.Bytes);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                // 每次只在队列锁内提交一个“批次”（批内仍是 TVP 集合写，不是逐行写），
                // 随即释放锁让采集线程插入新批；下一轮无等待继续，因此不限制 SQL 总吞吐。
                var delivered = await uploader.FlushSpoolAsync(1, ct).ConfigureAwait(false);
                if (delivered > 0)
                {
                    await Task.Yield();
                    continue;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                // R2：单轮失败不退出循环（避免服务重启风暴），延迟后继续。
                _logger.LogError(ex, "SQL Writer 单轮排空异常，延迟 {Delay}s 后重试", _options.UploadOfflineRetrySeconds);
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, _options.UploadOfflineRetrySeconds)), ct).ConfigureAwait(false);
                continue;
            }

            await Task.Delay(_options.DeliveryIdleDelayMilliseconds, ct).ConfigureAwait(false);
        }
    }

    [SupportedOSPlatform("windows")]
    private async Task CollectWindowsMetricsAsync(
        PerfCounterCollector? perf,
        Dictionary<string, EventLogCursor> evtCursors,
        BatchUploader uploader,
        CancellationToken ct)
    {
        // R1 Supervisor：单模块失败只影响自己，指数退避重试，不中断其他模块。
        await _moduleSupervisor.RunAsync("Performance", ModuleEffectiveEnabled("Performance"),
            async () => await SafeStep("PerfCounter", () => CollectPerfAsync(perf, uploader, ct)).ConfigureAwait(false)).ConfigureAwait(false);
        await _moduleSupervisor.RunAsync("WindowsEventLog", ModuleEffectiveEnabled("WindowsEventLog"),
            async () =>
            {
                await SafeStep("EventLog", () => CollectEventLogAsync(evtCursors, uploader, ct)).ConfigureAwait(false);
                SaveCursors(_evtCursorFile, evtCursors);
            }).ConfigureAwait(false);
    }

    [SupportedOSPlatform("windows")]
    private async Task CollectWindowsStateAsync(BatchUploader uploader, CancellationToken ct)
    {
        await _moduleSupervisor.RunAsync("IisAppPools", ModuleEffectiveEnabled("IisAppPools"),
            async () => await SafeStep("AppPool", () => CollectAppPoolAsync(uploader, ct)).ConfigureAwait(false)).ConfigureAwait(false);
        await _moduleSupervisor.RunAsync("WindowsServices", ModuleEffectiveEnabled("WindowsServices"),
            async () => await SafeStep("ServiceStatus", () => CollectServiceStatusAsync(uploader, ct)).ConfigureAwait(false)).ConfigureAwait(false);
    }

    private void ValidateOptions()
    {
        _options.ResourceLimits.Validate();
        if (string.IsNullOrWhiteSpace(_options.AgentId)) throw new InvalidOperationException("Agent:AgentId 不能为空");
        if (string.IsNullOrWhiteSpace(_options.Token)) throw new InvalidOperationException("Agent:Token 不能为空");
        if (!Uri.TryCreate(_options.CenterBaseUrl, UriKind.Absolute, out _))
            throw new InvalidOperationException("Agent:CenterBaseUrl 必须是绝对 URL");
        if (_expectedServerId < 0) throw new InvalidOperationException("Agent:ServerId 不能为负数");
        if (_options.InitialIisLookbackDays < 0)
            throw new InvalidOperationException("Agent:InitialIisLookbackDays 不能为负数；0 表示不限制首次回读范围");
        if (_options.InitialUlsLookbackDays < 0)
            throw new InvalidOperationException("Agent:InitialUlsLookbackDays 不能为负数；0 表示不限制首次回读范围");
        if (_options.BatchMaxLines <= 0)
            throw new InvalidOperationException("Agent:BatchMaxLines 必须大于 0；它只控制单批内存，不限制循环批次数");
        if (_options.UploadChunkSize <= 0)
            throw new InvalidOperationException("Agent:UploadChunkSize 必须大于 0");
        if (_options.LogIdleDelayMilliseconds is < 10 or > 60_000)
            throw new InvalidOperationException("Agent:LogIdleDelayMilliseconds 必须在 10-60000 之间");
        if (_options.LogDiscoveryIntervalSeconds is < 1 or > 3600)
            throw new InvalidOperationException("Agent:LogDiscoveryIntervalSeconds 必须在 1-3600 之间");
        if (_options.CursorCheckpointIntervalSeconds is < 1 or > 300)
            throw new InvalidOperationException("Agent:CursorCheckpointIntervalSeconds 必须在 1-300 之间");
        if (_options.CollectIntervalSeconds < 5 || _options.HeartbeatIntervalSeconds < 5)
            throw new InvalidOperationException("Agent:CollectIntervalSeconds/HeartbeatIntervalSeconds 不能小于 5");
        if (_options.StateCollectionIntervalSeconds < 10)
            throw new InvalidOperationException("Agent:StateCollectionIntervalSeconds 不能小于 10");
        if (_options.SpoolRecoveryBatchSize <= 0)
            throw new InvalidOperationException("Agent:SpoolRecoveryBatchSize 必须大于 0");
        if (_options.UploadOfflineRetrySeconds < 0)
            throw new InvalidOperationException("Agent:UploadOfflineRetrySeconds 不能为负数");
        if (_options.SpoolMaxFiles < 0 || _options.SpoolMaxBytes < 0 || _options.SpoolMinFreeBytes < 0)
            throw new InvalidOperationException("Agent spool 容量配置不能为负数");
        if (_options.DeliveryIdleDelayMilliseconds is < 10 or > 60_000)
            throw new InvalidOperationException("Agent:DeliveryIdleDelayMilliseconds 必须在 10-60000 之间");
        if (_options.SqlCommandTimeoutSeconds < 5)
            throw new InvalidOperationException("Agent:SqlCommandTimeoutSeconds 不能小于 5");
        if (UsesSqlTransport() && string.IsNullOrWhiteSpace(_options.SqlConnectionString))
            throw new InvalidOperationException("Agent:IngestTransport=SqlStoredProcedure 时必须通过安全配置提供 SqlConnectionString");
    }

    private bool UsesSqlTransport()
    {
        if (string.Equals(_options.IngestTransport, "Sql", StringComparison.OrdinalIgnoreCase)
            || string.Equals(_options.IngestTransport, "SqlStoredProcedure", StringComparison.OrdinalIgnoreCase))
            return true;
        if (string.Equals(_options.IngestTransport, "Http", StringComparison.OrdinalIgnoreCase)) return false;
        throw new InvalidOperationException("Agent:IngestTransport 只支持 SqlStoredProcedure 或 Http");
    }

    private async Task SafeStep(string name, Func<Task> action)
    {
        try { await action().ConfigureAwait(false); }
        catch (AgentIdentityException) { throw; }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            // 记录后继续冒泡：Supervisor 负责分类（Failed/PermissionDenied）与指数退避（总 PRD v2 第 8 章）。
            _logger.LogWarning(ex, "采集步骤 {Name} 失败（将上报 Supervisor）", name);
            throw;
        }
    }

    private async Task RunLogLoopAsync(
        IisLogCollector iisCollector,
        UlsLogCollector ulsCollector,
        Dictionary<string, IisLogCursor> iisCursors,
        Dictionary<string, UlsLogCursor> ulsCursors,
        BatchUploader uploader,
        LocalSpoolStore spool,
        bool dedicatedDelivery,
        CancellationToken ct)
    {
        IReadOnlyList<string> iisFiles = Array.Empty<string>();
        IReadOnlyList<string> ulsFiles = Array.Empty<string>();
        var nextDiscovery = DateTime.MinValue;
        var lastCheckpoint = DateTime.UtcNow;
        var nextProgressLog = DateTime.UtcNow.AddSeconds(30);
        var previousProgressAt = DateTime.UtcNow;
        var previousIisLines = 0L;
        var previousUlsLines = 0L;
        var iisFirst = true;
        var cursorDirty = false;

        while (!ct.IsCancellationRequested)
        {
            if (IdentityBlocked)
            {
                // AC-08：身份冲突时停止采集与游标推进，控制核心（心跳/配置轮询/Writer）保持在线。
                if (cursorDirty)
                {
                    SaveCursors(_cursorFile, iisCursors);
                    SaveCursors(_ulsCursorFile, ulsCursors);
                    lastCheckpoint = DateTime.UtcNow;
                    cursorDirty = false;
                }
                await Task.Delay(_options.LogIdleDelayMilliseconds, ct).ConfigureAwait(false);
                continue;
            }

            if (_resourceGovernor.ShouldDeferNonCriticalCollection)
            {
                // 默认只在 Private Bytes 接近 3 GiB 硬上限时触发；CPU 交给 Job Object 的 10% 硬限流。
                if (cursorDirty)
                {
                    SaveCursors(_cursorFile, iisCursors);
                    SaveCursors(_ulsCursorFile, ulsCursors);
                    lastCheckpoint = DateTime.UtcNow;
                    cursorDirty = false;
                }
                await Task.Delay(_options.LogIdleDelayMilliseconds, ct).ConfigureAwait(false);
                continue;
            }

            var now = DateTime.UtcNow;
            if (now >= nextDiscovery)
            {
                // 模块开关（R1）：关闭的模块不枚举目录、不打开日志文件。
                iisFiles = ModuleEffectiveEnabled("IisTraffic")
                    ? DiscoverLogFiles(_options.IisLogDirectory, _options.IisLogRecursive)
                    : Array.Empty<string>();
                ulsFiles = ModuleEffectiveEnabled("UlsErrors") && !string.IsNullOrWhiteSpace(_options.UlsLogDirectory)
                    ? DiscoverLogFiles(_options.UlsLogDirectory, recursive: false)
                    : Array.Empty<string>();
                nextDiscovery = now.AddSeconds(_options.LogDiscoveryIntervalSeconds);
            }

            LogPassResult iisPass = new();
            LogPassResult ulsPass = new();
            // R1 Supervisor：IIS/ULS 各自独立状态机——一个模块失败（退避重试）不阻断另一个。
            await _moduleSupervisor.RunAsync("IisTraffic", ModuleEffectiveEnabled("IisTraffic"),
                async () => { iisPass = await CollectIisPassAsync(iisCollector, iisFiles, iisCursors, ct).ConfigureAwait(false); }).ConfigureAwait(false);
            await _moduleSupervisor.RunAsync("UlsErrors", ModuleEffectiveEnabled("UlsErrors"),
                async () => { ulsPass = await CollectUlsPassAsync(ulsCollector, ulsFiles, ulsCursors, uploader, ct).ConfigureAwait(false); }).ConfigureAwait(false);
            iisFirst = !iisFirst;
            cursorDirty |= iisPass.CursorChanged || ulsPass.CursorChanged;

            var iisBacklog = CalculateBacklog(
                iisFiles, iisCursors,
                static c => c.Position,
                static c => c.LastRecordUtc);
            var ulsBacklog = CalculateBacklog(
                ulsFiles, ulsCursors,
                static c => c.Position,
                static c => c.LastRecordUtc);
            _logTelemetry.UpdateBacklog(
                iisBacklog.UnreadBytes,
                ulsBacklog.UnreadBytes,
                iisBacklog.LagSeconds,
                ulsBacklog.LagSeconds);

            now = DateTime.UtcNow;
            if (cursorDirty && now - lastCheckpoint >= TimeSpan.FromSeconds(_options.CursorCheckpointIntervalSeconds))
            {
                SaveCursors(_cursorFile, iisCursors);
                SaveCursors(_ulsCursorFile, ulsCursors);
                lastCheckpoint = now;
                cursorDirty = false;
            }

            if (now >= nextProgressLog)
            {
                var snapshot = _logTelemetry.Snapshot;
                var elapsed = Math.Max(0.001, (now - previousProgressAt).TotalSeconds);
                var iisRate = (snapshot.IisLinesProcessed - previousIisLines) / elapsed;
                var ulsRate = (snapshot.UlsLinesProcessed - previousUlsLines) / elapsed;
                if (iisRate > 0 || ulsRate > 0 || snapshot.IisUnreadBytes > 0
                    || snapshot.UlsUnreadBytes > 0 || spool.Count > 0)
                {
                    _logger.LogInformation(
                        "日志连续排空：IIS={IisRate:F0} 行/秒，ULS={UlsRate:F0} 行/秒；未读 IIS={IisUnread} bytes/ULS={UlsUnread} bytes；spool={SpoolCount} 批/{SpoolBytes} bytes",
                        iisRate, ulsRate, snapshot.IisUnreadBytes, snapshot.UlsUnreadBytes,
                        spool.Count, spool.Bytes);
                }
                previousIisLines = snapshot.IisLinesProcessed;
                previousUlsLines = snapshot.UlsLinesProcessed;
                previousProgressAt = now;
                nextProgressLog = now.AddSeconds(30);
            }

            var blocked = iisPass.Blocked || ulsPass.Blocked;
            var liveProgress = iisPass.CursorChanged || ulsPass.CursorChanged;
            var completeBacklog = iisPass.HasMoreCompleteLines || ulsPass.HasMoreCompleteLines;
            if (blocked)
            {
                await Task.Delay(_options.LogIdleDelayMilliseconds, ct).ConfigureAwait(false);
                continue;
            }

            if (liveProgress || completeBacklog)
            {
                // 只让出调度权，不计时等待；下一轮立刻继续下一批，因此 BatchMaxLines 不是吞吐上限。
                await Task.Yield();
                continue;
            }

            // HTTP 兼容模式沿用“实时优先、追平后补传”。SQL 模式由独立 Writer 并行排空，采集线程绝不等待 SQL。
            if (!dedicatedDelivery)
            {
                var recovered = await uploader.FlushSpoolAsync(_options.SpoolRecoveryBatchSize, ct).ConfigureAwait(false);
                if (recovered > 0)
                {
                    await Task.Yield();
                    continue;
                }
            }

            if (cursorDirty)
            {
                SaveCursors(_cursorFile, iisCursors);
                SaveCursors(_ulsCursorFile, ulsCursors);
                lastCheckpoint = DateTime.UtcNow;
                cursorDirty = false;
            }
            await Task.Delay(_options.LogIdleDelayMilliseconds, ct).ConfigureAwait(false);
        }
    }

    private async Task<LogPassResult> CollectIisPassAsync(
        IisLogCollector collector,
        IReadOnlyList<string> files,
        Dictionary<string, IisLogCursor> cursors,
        CancellationToken ct)
    {
        var result = new LogPassResult();
        var nowUtc = DateTime.UtcNow;

        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            if (_resourceGovernor.ShouldDeferNonCriticalCollection)
                return result with { Blocked = true, HasMoreCompleteLines = true };

            try
            {
                cursors.TryGetValue(file, out var existing);
                var selection = IisLogInitialReadPolicy.Select(
                    file, existing, nowUtc, _options.InitialIisLookbackDays);
                var cursor = selection.Cursor;
                if (selection.SkippedHistoricalContent)
                {
                    cursors[file] = cursor;
                    result = result with { CursorChanged = true };
                    _logger.LogInformation(
                        "IIS 首次部署保护：{File} 超过 {Days} 天，从文件末尾建游标，跳过 {Bytes} bytes",
                        file, _options.InitialIisLookbackDays, selection.SkippedBytes);
                    continue;
                }

                var info = new FileInfo(file);
                if (!info.Exists || info.Length == cursor.Position) continue;

                var batch = await collector.CollectOnceWithResultAsync(file, cursor, ct).ConfigureAwait(false);
                if (!batch.IsDurable)
                {
                    _logger.LogError("IIS 批次未送达且未可靠落盘，游标保持不变：{File}", file);
                    return result with { Blocked = true, HasMoreCompleteLines = true };
                }

                cursors[file] = cursor;
                _logTelemetry.RecordIis(batch.LinesRead, batch.BytesConsumed);
                if (batch.LinesRead > 0 && batch.ParsedLines == 0)
                    _logger.LogWarning(
                        "日志文件疑似格式异常：{File} 本批读取 {Lines} 行全部解析失败（游标仍推进）。可能原因：文件损坏/非 W3C 格式/被覆盖。",
                        file, batch.LinesRead);
                result = result with
                {
                    CursorChanged = result.CursorChanged || batch.BytesConsumed > 0,
                    HasMoreCompleteLines = result.HasMoreCompleteLines
                                           || (batch.LinesRead >= _options.BatchMaxLines && batch.HasMore),
                    Lines = result.Lines + batch.LinesRead,
                    Bytes = result.Bytes + batch.BytesConsumed
                };
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "读取 IIS 日志失败，本轮跳过：{File}", file);
            }
        }

        return result;
    }

    private async Task<LogPassResult> CollectUlsPassAsync(
        UlsLogCollector collector,
        IReadOnlyList<string> files,
        Dictionary<string, UlsLogCursor> cursors,
        BatchUploader uploader,
        CancellationToken ct)
    {
        var pass = new LogPassResult();
        var nowUtc = DateTime.UtcNow;

        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            if (_resourceGovernor.ShouldDeferNonCriticalCollection)
                return pass with { Blocked = true, HasMoreCompleteLines = true };

            try
            {
                cursors.TryGetValue(file, out var existing);
                var selection = UlsLogInitialReadPolicy.Select(
                    file, existing, nowUtc, _options.InitialUlsLookbackDays);
                var cursor = selection.Cursor;
                if (selection.SkippedHistoricalContent)
                {
                    cursors[file] = cursor;
                    pass = pass with { CursorChanged = true };
                    _logger.LogInformation(
                        "ULS 首次部署保护：{File} 超过 {Days} 天，从文件末尾建游标，跳过 {Bytes} bytes",
                        file, _options.InitialUlsLookbackDays, selection.SkippedBytes);
                    continue;
                }

                var info = new FileInfo(file);
                if (!info.Exists || info.Length == cursor.Position) continue;

                var working = CloneUlsCursor(cursor);
                var batch = collector.ReadIncrementalWithResult(file, working, _options.BatchMaxLines);
                var items = batch.Entries.Select(e => new
                {
                    type = "uls_log",
                    payload = new
                    {
                        serverId = _options.ServerId,
                        timestamp = e.TimestampUtc,
                        process = e.Process,
                        product = e.Product,
                        category = e.Category,
                        level = e.Level,
                        correlationId = e.CorrelationId,
                        message = e.Message,
                        serverName = e.ServerName,
                        occurrenceCount = e.OccurrenceCount,
                        lineKey = HashKey($"{_options.ServerId}|{e.TimestampUtc:O}|{e.CorrelationId}|{e.Category}|{e.Message}")
                    }
                });

                if (!await UploadUlsChunkedAsync(
                        uploader, items, file, cursor.Position, batch.NewPosition, ct).ConfigureAwait(false))
                {
                    _logger.LogError("ULS 批次未送达且未可靠落盘，游标保持不变：{File}", file);
                    return pass with { Blocked = true, HasMoreCompleteLines = true };
                }

                cursors[file] = working;
                _logTelemetry.RecordUls(batch.LinesRead, batch.BytesConsumed);
                pass = pass with
                {
                    CursorChanged = pass.CursorChanged || batch.BytesConsumed > 0,
                    HasMoreCompleteLines = pass.HasMoreCompleteLines
                                           || (batch.LinesRead >= _options.BatchMaxLines && batch.HasMore),
                    Lines = pass.Lines + batch.LinesRead,
                    Bytes = pass.Bytes + batch.BytesConsumed
                };
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "读取 ULS 日志失败，本轮跳过：{File}", file);
            }
        }

        return pass;
    }

    private IReadOnlyList<string> DiscoverLogFiles(string? directory, bool recursive)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            return Array.Empty<string>();

        try
        {
            var search = recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
            return Directory.EnumerateFiles(directory, "*.log", search)
                .Select(path => (Path: path, LastWriteUtc: File.GetLastWriteTimeUtc(path)))
                .OrderByDescending(x => x.LastWriteUtc)
                .Select(x => x.Path)
                .ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "枚举日志目录失败：{Directory}", directory);
            return Array.Empty<string>();
        }
    }

    private static BacklogSnapshot CalculateBacklog<TCursor>(
        IReadOnlyList<string> files,
        IReadOnlyDictionary<string, TCursor> cursors,
        Func<TCursor, long> getPosition,
        Func<TCursor, DateTime?> getLastRecordUtc)
        where TCursor : class
    {
        long totalUnread = 0;
        var maxLag = 0;
        var nowUtc = DateTime.UtcNow;

        foreach (var file in files)
        {
            try
            {
                var info = new FileInfo(file);
                if (!info.Exists) continue;
                var hasCursor = cursors.TryGetValue(file, out var cursor);
                var position = hasCursor ? Math.Max(0, getPosition(cursor!)) : 0;
                var unread = position <= info.Length ? info.Length - position : info.Length;
                if (unread <= 0) continue;
                totalUnread = totalUnread > long.MaxValue - unread ? long.MaxValue : totalUnread + unread;

                var reference = hasCursor ? getLastRecordUtc(cursor!) : null;
                reference ??= info.LastWriteTimeUtc;
                var lag = Math.Max(0, (nowUtc - reference.Value).TotalSeconds);
                maxLag = Math.Max(maxLag, lag >= int.MaxValue ? int.MaxValue : (int)lag);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 文件轮转/删除是正常竞争；下一次发现周期会刷新目录快照。
            }
        }

        return new BacklogSnapshot(totalUnread, maxLag);
    }

    private readonly record struct LogPassResult(
        bool CursorChanged = false,
        bool HasMoreCompleteLines = false,
        bool Blocked = false,
        long Lines = 0,
        long Bytes = 0);

    private readonly record struct BacklogSnapshot(long UnreadBytes, int LagSeconds);

    [SupportedOSPlatform("windows")]
    private async Task CollectPerfAsync(PerfCounterCollector? perf, BatchUploader uploader, CancellationToken ct)
    {
        if (perf == null) return;
        var s = perf.Collect();
        // R3：指标无效（内存信息不可用/磁盘计数器缺失）时不入库存伪装值（0/100），告警并跳过本样本；
        // 页面显示"无新数据/过期"而非绿色健康（总 PRD v2 13.3）。
        if (!s.IsValid)
        {
            _logger.LogWarning("Perf 样本无效，跳过入库：{ErrorCode}（CPU={Cpu}%, 内存可用={Avail}MB, 磁盘最小={Disk}%）",
                s.ErrorCode, s.CpuPercent, s.MemoryAvailableMb, s.DiskFreePercentMin);
            return;
        }
        var items = new List<object>
        {
            new { type = "server_perf", payload = new
            {
                collectTime = s.CollectTimeUtc,
                serverId = _options.ServerId,
                cpuPercent = (decimal)s.CpuPercent,
                processorQueueLength = (decimal)s.ProcessorQueueLength,
                memoryAvailableMb = s.MemoryAvailableMb,
                memoryAvailablePercent = (decimal)s.MemoryAvailablePercent,
                diskFreePercentMin = (decimal)s.DiskFreePercentMin,
                iisCurrentConnections = s.IisCurrentConnections,
                aspnetRequestsQueued = s.AspnetRequestsQueued,
                aspnetRequestWaitTimeMs = s.AspnetRequestWaitTimeMs,
                isValid = s.IsValid,
                errorCode = s.ErrorCode
            }},
            new { type = "server_perf_detail", payload = new
            {
                collectTime = s.CollectTimeUtc,
                diskReadLatencyMs = s.DiskReadLatencyMs,
                diskWriteLatencyMs = s.DiskWriteLatencyMs,
                diskReadIops = s.DiskReadIops,
                diskWriteIops = s.DiskWriteIops,
                diskQueueLength = s.DiskQueueLength,
                nicRxBytesPerSec = s.NicRxBytesPerSec,
                nicTxBytesPerSec = s.NicTxBytesPerSec,
                nicUtilizationPercent = s.NicUtilizationPercent,
                aspnetRequestsPerSec = s.AspnetRequestsPerSec,
                aspnetRequestsExecuting = s.AspnetRequestsExecuting,
                aspnetRequestsRejectedDelta = s.AspnetRequestsRejectedDelta,
                gcTimePercent = s.GcTimePercent,
                pagesPerSec = s.PagesPerSec,
                pageFaultsPerSec = s.PageFaultsPerSec,
                diskVolumesJson = s.DiskVolumes.Count == 0
                    ? null
                    : System.Text.Json.JsonSerializer.Serialize(s.DiskVolumes),
                topProcessesJson = s.TopProcesses.Count == 0
                    ? null
                    : System.Text.Json.JsonSerializer.Serialize(s.TopProcesses)
            }}
        };
        foreach (var process in s.W3wpProcesses)
        {
            items.Add(new
            {
                type = "w3wp_process",
                payload = new
                {
                    collectTime = s.CollectTimeUtc,
                    appPoolName = process.AppPoolName,
                    processId = process.ProcessId,
                    processInstance = process.ProcessInstance,
                    cpuPercent = process.CpuPercent,
                    privateBytes = process.PrivateBytes,
                    workingSetBytes = process.WorkingSetBytes,
                    threadCount = process.ThreadCount,
                    handleCount = process.HandleCount,
                    gcTimePercent = process.GcTimePercent
                }
            });
        }
        if (s.ProcessAnomaly is { } anomaly)
        {
            var primary = anomaly.Processes.FirstOrDefault();
            var dump = new ProcessDumpCapture.Result("Disabled", null, null);
            if (_options.CaptureProcessDumpOnAnomaly && primary != null &&
                primary.ProcessId != Environment.ProcessId)
            {
                dump = ProcessDumpCapture.TryCapture(
                    primary.ProcessId, primary.ProcessName,
                    _options.ProcessDumpDirectory, _options.ProcessDumpMaxPerDay);
                _logger.LogWarning("进程异常 dump：{Status} {Path} {Bytes}",
                    dump.Status, dump.Path, dump.Bytes);
            }
            items.Add(new
            {
                type = "process_forensics",
                payload = new
                {
                    collectTime = s.CollectTimeUtc,
                    hostCpuPercent = (decimal?)anomaly.HostCpuPercent,
                    triggerReason = anomaly.TriggerReason,
                    processCount = anomaly.Processes.Count,
                    processesJson = System.Text.Json.JsonSerializer.Serialize(anomaly.Processes),
                    primaryProcessId = primary?.ProcessId,
                    primaryProcessName = primary?.ProcessName,
                    primaryExecutablePath = primary?.ExecutablePath,
                    primaryCommandLine = primary?.CommandLine,
                    primaryCpuPercent = primary?.CpuPercent is double pc ? (decimal?)pc : null,
                    primaryPrivateBytes = primary?.PrivateBytes,
                    primaryThreadCount = primary?.ThreadCount,
                    primaryStartUtc = primary?.StartTimeUtc,
                    primaryParentProcessId = primary?.ParentProcessId,
                    dumpPath = dump.Path,
                    dumpBytes = dump.Bytes,
                    dumpStatus = dump.Status
                }
            });
        }
        var batch = BuildBatch(items);
        await LogIfNotDurableAsync("PerfCounter", uploader.UploadAsync(batch, ct)).ConfigureAwait(false);
    }

    [SupportedOSPlatform("windows")]
    private async Task CollectEventLogAsync(Dictionary<string, EventLogCursor> cursors, BatchUploader uploader, CancellationToken ct)
    {
        var working = CloneEventCursors(cursors);
        var collector = new EventLogCollector();
        var entries = collector.ReadDefault(working);
        if (entries.Count == 0)
        {
            ReplaceCursors(cursors, working);
            return;
        }

        var items = entries.Select(e => new
        {
            type = "event_log",
            payload = new
            {
                serverId = _options.ServerId,
                timeCreated = e.TimeCreatedUtc,
                logName = e.LogName,
                eventId = e.EventId,
                provider = e.Provider,
                level = e.Level,
                machineName = e.MachineName,
                message = e.Message,
                correlationActivityId = e.CorrelationActivityId,
                // R3：稳定幂等键 = Channel + EventRecordId（清空回退/同秒同 EventId 不同消息不再碰撞）。
                // AC-11：事件日志清空后 RecordId 从 1 重置，仅 (LogName,RecordId) 会与新事件碰撞
                // 导致中心幂等吞掉新事件；加 TimeCreated 后同事件重发幂等、清空后新事件不碰撞。
                lineKey = HashKey($"{_options.ServerId}|{e.LogName}|{e.RecordId}|{e.TimeCreatedUtc.Ticks}")
            }
        });
        if (await UploadChunkedAsync(uploader, items, ct).ConfigureAwait(false))
        {
            ReplaceCursors(cursors, working);
            _logger.LogInformation("EventLog 上传/落盘 {Count} 条", entries.Count);
        }
        else
        {
            _logger.LogError("EventLog 批次未送达且未可靠落盘，游标保持不变");
        }
    }

    [SupportedOSPlatform("windows")]
    private async Task CollectAppPoolAsync(BatchUploader uploader, CancellationToken ct)
    {
        var pools = new AppPoolCollector().Collect();
        if (pools.Count == 0) return;
        var now = DateTime.UtcNow;
        var items = pools.Select(p => new
        {
            type = "app_pool",
            payload = new
            {
                serverId = _options.ServerId,
                collectTime = now,
                name = p.Name,
                state = p.State,
                processId = p.ProcessId,
                lastRecycleUtc = p.LastRecycleUtc,
                unplannedRecycleCount24h = p.UnplannedRecycleCount24h,
                recycleReasons24h = p.RecycleReasons24h is { Count: > 0 }
                    ? System.Text.Json.JsonSerializer.Serialize(p.RecycleReasons24h)
                    : null
            }
        });
        await LogIfNotDurableAsync("AppPool", uploader.UploadAsync(BuildBatch(items), ct)).ConfigureAwait(false);
    }

    [SupportedOSPlatform("windows")]
    private async Task CollectServiceStatusAsync(BatchUploader uploader, CancellationToken ct)
    {
        // R3：服务列表可配置（AgentOptions.WindowsServiceNames），不再硬编码。
        var statuses = new ServiceStatusCollector().Collect(_options.WindowsServiceNames);
        if (statuses.Count == 0) return;
        var items = statuses.Select(s => new
        {
            type = "service_status",
            payload = new
            {
                serverId = _options.ServerId,
                collectTime = s.CollectTimeUtc,
                serviceName = s.ServiceName,
                displayName = s.DisplayName,
                status = s.Status
            }
        });
        await LogIfNotDurableAsync("ServiceStatus", uploader.UploadAsync(BuildBatch(items), ct)).ConfigureAwait(false);
    }

    private async Task<bool> UploadChunkedAsync<T>(BatchUploader uploader, IEnumerable<T> items, CancellationToken ct)
    {
        var size = _options.UploadChunkSize > 0 ? _options.UploadChunkSize : 500;
        foreach (var chunk in items.Chunk(size))
        {
            var result = await uploader.UploadAsync(BuildBatch(chunk), ct).ConfigureAwait(false);
            if (!result.IsDurable) return false;
        }
        return true;
    }

    private async Task<bool> UploadUlsChunkedAsync<T>(
        BatchUploader uploader,
        IEnumerable<T> items,
        string filePath,
        long startPosition,
        long endPosition,
        CancellationToken ct)
    {
        var chunkIndex = 0;
        foreach (var chunk in items.Chunk(_options.UploadChunkSize))
        {
            var batchId = "uls-" + HashKey(
                $"{_options.AgentId}|{Path.GetFullPath(filePath)}|{startPosition}|{endPosition}|{chunkIndex++}");
            var result = await uploader.UploadAsync(BuildBatch(chunk, batchId), ct).ConfigureAwait(false);
            if (!result.IsDurable) return false;
        }
        return true;
    }

    private async Task LogIfNotDurableAsync(string collector, Task<BatchUploadResult> uploadTask)
    {
        var result = await uploadTask.ConfigureAwait(false);
        if (!result.IsDurable)
            _logger.LogError("{Collector} 批次未送达且未可靠落盘：{Detail}", collector, result.Detail);
    }

    private string BuildBatch<T>(IEnumerable<T> items, string? batchId = null)
        => JsonSerializer.Serialize(new
        {
            batchId = batchId ?? $"{_options.AgentId}-{DateTime.UtcNow:yyyyMMddHHmmssfff}-{Guid.NewGuid():N}",
            agentId = _options.AgentId,
            items
        });

    private async Task<PersistedAgentIdentity> ResolveIdentityAsync(HttpClient http, CancellationToken ct)
    {
        var cached = LoadIdentity();
        try
        {
            var identity = await RequestHeartbeatIdentityAsync(http, cached, ct).ConfigureAwait(false);
            return identity ?? throw new AgentIdentityException(
                _identityBlockReason ?? "中心拒绝 Agent 身份绑定");
        }
        catch (AgentIdentityException) { throw; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            if (cached != null && IsIdentityCompatible(cached))
            {
                _logger.LogWarning(ex,
                    "中心暂不可用，使用已验证缓存身份继续离线采集：AgentId={AgentId}, ServerId={ServerId}",
                    cached.AgentId, cached.ServerId);
                return cached;
            }
            throw new InvalidOperationException("Agent 首次启动必须成功连接中心并绑定 ServerNode；当前没有可用缓存身份", ex);
        }
    }

    private async Task SendHeartbeatAsync(HttpClient http, CancellationToken ct)
    {
        try
        {
            var identity = await RequestHeartbeatIdentityAsync(http, LoadIdentity(), ct).ConfigureAwait(false);
            if (identity == null)
                _logger.LogWarning("心跳身份无效：AgentId={AgentId} 保持 ServiceBlocked/IdentityConflict，停止采集（控制核心在线）", _options.AgentId);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "心跳上报失败，继续使用已绑定 ServerId={ServerId}", _options.ServerId);
        }
    }

    // ================= R1 模块化控制（总 PRD v2 第 5/6 章）=================

    /// <summary>生效开关 = 本地值 + 中心三态覆盖（LocalControlOnly/LocalLocked 时本地优先）。</summary>
    private bool ModuleEffectiveEnabled(string moduleKey)
    {
        if (moduleKey == "ProcessActivity" && !_options.ProcessActivity.AllowCapture) return false;
        var local = _options.IsModuleEnabledLocally(moduleKey);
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

    private string ModuleRemoteControlState(string moduleKey)
    {
        if (moduleKey == "ProcessActivity" && !_options.ProcessActivity.AllowCapture) return "BlockedByLocalPolicy";
        // PRD 6.3：远程通道关闭 = RemoteDisabled；本地禁止覆盖 = BlockedByLocalPolicy；否则可中心控制。
        if (!_options.RemoteConfiguration.Enabled) return "RemoteDisabled";
        if (!_options.AllowRemoteOverride(moduleKey)) return "BlockedByLocalPolicy";
        return "Available";
    }

    /// <summary>心跳附带各模块状态（R1 Supervisor：真实状态机 + 退避 + 最后成功时间）。</summary>
    private object[] BuildModuleStatusPayload()
    {
        var list = new List<object>();
        foreach (var def in AgentModuleCatalog.All.Values
                     .Where(d => d.AgentType == AgentModuleCatalog.MonitoringAgentType))
        {
            var local = _options.IsModuleEnabledLocally(def.ModuleKey);
            var effective = ModuleEffectiveEnabled(def.ModuleKey);
            var snapshot = _moduleSupervisor.Snapshot(def.ModuleKey);
            var state = snapshot?.State.ToString() ?? (effective ? "Running" : "Disabled");
            // 退避中且曾失败 → 上报 Failed 语义；未跟踪且启用 → Starting（等待首次执行）。
            if (snapshot == null && effective) state = "Starting";
            list.Add(new
            {
                moduleKey = def.ModuleKey,
                localEnabled = local,
                allowRemoteOverride = _options.AllowRemoteOverride(def.ModuleKey),
                remoteOverrideMode = CurrentRemoteMode(def.ModuleKey),
                effectiveEnabled = effective,
                configSource = ModuleConfigSource(def.ModuleKey, local),
                remoteControlState = ModuleRemoteControlState(def.ModuleKey),
                runtimeState = state,
                consecutiveFailures = snapshot?.ConsecutiveFailures ?? 0,
                lastSuccessUtc = snapshot?.LastSuccessUtc,
                nextAttemptUtc = snapshot?.NextAttemptUtc,
                lastErrorCode = snapshot?.LastErrorCode
            });
        }
        return list.ToArray();
    }

    /// <summary>配置轮询循环（默认 30s），与心跳（60s）解耦：一个失败不影响另一个（总 PRD v2 6.4）。</summary>
    /// <summary>AC-07：最后有效配置持久化到 state/remote-config.json，重启后恢复，不依赖中心在线。</summary>
    private void LoadPersistedRemoteConfig()
    {
        try
        {
            if (!File.Exists(_storage.RemoteConfigFile)) return;
            using var doc = JsonDocument.Parse(File.ReadAllText(_storage.RemoteConfigFile));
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
            _logger.LogInformation("已从 {File} 恢复最后有效远程配置（版本 {Version}）", _storage.RemoteConfigFile, _appliedConfigVersion);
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
            var payload = JsonSerializer.Serialize(new
            {
                version,
                overrides = snapshot.Select(kv => new { key = kv.Key, mode = kv.Value }).ToArray(),
                savedAtUtc = DateTime.UtcNow
            });
            File.WriteAllText(_storage.RemoteConfigFile, payload);
        }
        catch (Exception ex) { _logger.LogWarning(ex, "持久化远程配置失败"); }
    }

    private async Task RunConfigLoopAsync(HttpClient http, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            if (!_options.RemoteConfiguration.Enabled)
            {
                _logger.LogInformation("远程配置通道已关闭（RemoteConfiguration.Enabled=false），模块仅由本地配置控制");
                await Task.Delay(TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
                continue;
            }
            try
            {
                if (DateTime.UtcNow >= _nextConfigPollUtc)
                {
                    await PollRemoteConfigAsync(http, ct).ConfigureAwait(false);
                    _nextConfigPollUtc = DateTime.UtcNow.AddSeconds(
                        Math.Max(10, _options.RemoteConfiguration.PollIntervalSeconds));
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "远程配置轮询失败，继续使用最后有效配置");
            }
            await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
        }
    }

    /// <summary>先查版本，变化才拉全量配置；服务端白名单校验，客户端只解析合法模块键。</summary>
    private async Task PollRemoteConfigAsync(HttpClient http, CancellationToken ct)
    {
        long desired;
        using (var versionReq = new HttpRequestMessage(HttpMethod.Get,
                   _options.CenterBaseUrl.TrimEnd('/') + "/api/agents/config/version"))
        {
            versionReq.Headers.Add("X-Agent-Token", _options.Token);
            using var versionResp = await http.SendAsync(versionReq, ct).ConfigureAwait(false);
            if (!versionResp.IsSuccessStatusCode) return;
            var versionBody = await versionResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(versionBody);
            desired = doc.RootElement.GetProperty("desiredConfigVersion").GetInt64();
        }
        if (desired == _appliedConfigVersion) return;

        using var configReq = new HttpRequestMessage(HttpMethod.Get,
            _options.CenterBaseUrl.TrimEnd('/') + "/api/agents/config");
        configReq.Headers.Add("X-Agent-Token", _options.Token);
        using var configResp = await http.SendAsync(configReq, ct).ConfigureAwait(false);
        if (!configResp.IsSuccessStatusCode) return;
        var configBody = await configResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        var parsed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        long parsedVersion = desired;
        using (var doc = JsonDocument.Parse(configBody))
        {
            var root = doc.RootElement;
            if (root.TryGetProperty("desiredConfigVersion", out var v) && v.TryGetInt64(out var pv)) parsedVersion = pv;
            if (root.TryGetProperty("modules", out var modules) && modules.ValueKind == JsonValueKind.Array)
            {
                foreach (var m in modules.EnumerateArray())
                {
                    var key = m.TryGetProperty("moduleKey", out var k) ? k.GetString() : null;
                    var mode = m.TryGetProperty("remoteOverrideMode", out var mm) ? mm.GetString() : "Inherit";
                    if (key != null && AgentModuleCatalog.IsValidForAgentType(AgentModuleCatalog.MonitoringAgentType, key))
                        parsed[key] = AgentModuleCatalog.ParseOverrideMode(mode);
                }
            }
        }
        lock (_remoteConfigLock)
        {
            _remoteOverrides = parsed;
            _appliedConfigVersion = parsedVersion;
        }
        PersistRemoteConfig();
        _logger.LogInformation("已应用中心模块配置：版本 {Version}，{Count} 个模块", parsedVersion, parsed.Count);
    }

    private async Task<PersistedAgentIdentity?> RequestHeartbeatIdentityAsync(
        HttpClient http, PersistedAgentIdentity? cached, CancellationToken ct)
    {
        var telemetry = _logTelemetry.Snapshot;
        var resource = _resourceGovernor.CurrentUsage;
        var body = JsonSerializer.Serialize(new
        {
            agentId = _options.AgentId,
            serverName = _options.ServerName,
            agentVersion = _options.AgentVersion,
            serverRole = _options.ServerRole,
            status = "Healthy",
            agentCpuPercent = resource.CpuPercent,
            agentPrivateMemoryMb = resource.PrivateMemoryMb,
            agentResourceLimited = resource.IsSoftLimited,
            iisUnreadBytes = telemetry.IisUnreadBytes,
            ulsUnreadBytes = telemetry.UlsUnreadBytes,
            iisCursorLagSeconds = telemetry.IisCursorLagSeconds,
            ulsCursorLagSeconds = telemetry.UlsCursorLagSeconds,
            spoolBytes = _spool?.Bytes ?? 0,
            spoolBatchCount = _spool?.Count ?? 0,
            iisLinesProcessed = telemetry.IisLinesProcessed,
            iisBytesProcessed = telemetry.IisBytesProcessed,
            ulsLinesProcessed = telemetry.UlsLinesProcessed,
            ulsBytesProcessed = telemetry.UlsBytesProcessed,
            appliedConfigVersion = _appliedConfigVersion,
            serviceState = IdentityBlocked ? "ServiceBlocked/IdentityConflict" : "Running",
            // 二次兜底：即使别处写入了超长原因，也保证心跳体不超契约上限（≤2000）
            identityBlockReason = Truncate(_identityBlockReason, IdentityBlockReasonMaxLength),
            modules = BuildModuleStatusPayload()
        });
        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        content.Headers.Add("X-Agent-Token", _options.Token);
        using var response = await http.PostAsync(
            _options.CenterBaseUrl.TrimEnd('/') + "/api/agents/heartbeat", content, ct).ConfigureAwait(false);
        var responseBody = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.Conflict)
                // 只保留响应体摘要：完整响应体可能上万字符，塞进心跳字段会反过来把心跳打死
                return BlockIdentity($"中心拒绝 Agent 身份绑定：{(int)response.StatusCode} {Truncate(responseBody, 300)}");
            throw new HttpRequestException($"心跳返回 {(int)response.StatusCode}: {responseBody}", null, response.StatusCode);
        }

        PersistedAgentIdentity identity;
        try
        {
            using var doc = JsonDocument.Parse(responseBody);
            var root = doc.RootElement;
            var serverId = root.TryGetProperty("serverId", out var sid)
                ? sid.GetInt64()
                : root.TryGetProperty("id", out var legacyId) ? legacyId.GetInt64() : 0;
            var environmentId = root.TryGetProperty("environmentId", out var eid) ? eid.GetInt64() : 0;
            var status = root.TryGetProperty("status", out var statusNode) ? statusNode.GetString() : null;
            identity = new PersistedAgentIdentity(_options.AgentId, serverId, environmentId, status, DateTime.UtcNow);
            // 心跳响应携带 desiredConfigVersion 作为加速提示：版本变化时下一次配置轮询立即拉取。
            if (root.TryGetProperty("desiredConfigVersion", out var dcv) && dcv.GetInt64() > _appliedConfigVersion)
                _nextConfigPollUtc = DateTime.MinValue;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return BlockIdentity("中心心跳响应缺少有效 serverId", ex);
        }

        if (!IsIdentityCompatible(identity))
            return BlockIdentity($"中心返回 ServerId={identity.ServerId} 与 Agent 配置/身份不一致（预期 {_expectedServerId}）");
        if (cached != null && cached.ServerId != identity.ServerId)
            return BlockIdentity($"中心 ServerId 从 {cached.ServerId} 变为 {identity.ServerId}，为避免数据串线已停止采集");
        if (_options.ServerId > 0 && _options.ServerId != identity.ServerId)
            return BlockIdentity($"运行期心跳 ServerId={identity.ServerId} 与当前 {_options.ServerId} 不一致");

        if (_identityBlockReason != null)
        {
            _logger.LogInformation("Agent 身份冲突已解除，恢复采集：AgentId={AgentId}", _options.AgentId);
            _identityBlockReason = null;
        }

        await AtomicFile.WriteAllTextAsync(
            _storage.IdentityFile, JsonSerializer.Serialize(identity), ct).ConfigureAwait(false);
        return identity;
    }

    /// <summary>AC-08：身份冲突时置位阻塞原因并停止采集（不抛异常，控制核心保持在线，心跳重试恢复）。</summary>
    private PersistedAgentIdentity? BlockIdentity(string reason, Exception? inner = null)
    {
        if (_identityBlockReason == null)
            _logger.LogError(inner, "Agent 身份冲突（ServiceBlocked/IdentityConflict），已停止采集，心跳继续重试：{Reason}", reason);
        _identityBlockReason = Truncate(reason, IdentityBlockReasonMaxLength);
        return null;
    }

    private bool IsIdentityCompatible(PersistedAgentIdentity identity)
        => identity.ServerId > 0
           && string.Equals(identity.AgentId, _options.AgentId, StringComparison.OrdinalIgnoreCase)
           && (_expectedServerId == 0 || identity.ServerId == _expectedServerId);

    private PersistedAgentIdentity? LoadIdentity()
    {
        if (!File.Exists(_storage.IdentityFile)) return null;
        try
        {
            return JsonSerializer.Deserialize<PersistedAgentIdentity>(
                File.ReadAllText(_storage.IdentityFile, Encoding.UTF8), JsonOptions);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "读取缓存 Agent 身份失败：{Path}", _storage.IdentityFile);
            return null;
        }
    }

    private List<SiteCollectionRef> LoadSites()
    {
        if (!File.Exists(_storage.SitesFile)) return new List<SiteCollectionRef>();
        try
        {
            return JsonSerializer.Deserialize<List<SiteCollectionRef>>(
                       File.ReadAllText(_storage.SitesFile, Encoding.UTF8), JsonOptions) ?? new();
        }
        catch { return new List<SiteCollectionRef>(); }
    }

    private async Task FetchSitesFromCenterAsync(HttpClient http, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get,
                _options.CenterBaseUrl.TrimEnd('/') + "/api/agents/sites");
            req.Headers.Add("X-Agent-Token", _options.Token);
            using var resp = await http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                _logger.LogWarning("拉取站点表返回 {Code}，沿用本地 sites.json", (int)resp.StatusCode);
                return;
            }
            var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("中心站点表响应不是 JSON 数组");
            await AtomicFile.WriteAllTextAsync(_storage.SitesFile, json, ct).ConfigureAwait(false);
            _logger.LogInformation("已从中心拉取站点表 -> {Path}", _storage.SitesFile);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { _logger.LogWarning(ex, "拉取站点表失败，沿用本地 sites.json"); }
    }

    private static Dictionary<string, T> LoadCursors<T>(string path)
    {
        if (!File.Exists(path)) return new();
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, T>>(
                       File.ReadAllText(path, Encoding.UTF8), JsonOptions) ?? new();
        }
        catch { return new(); }
    }

    private void SaveCursors<T>(string path, Dictionary<string, T> cursors)
    {
        try { AtomicFile.WriteAllText(path, JsonSerializer.Serialize(cursors)); }
        catch (Exception ex) { _logger.LogWarning(ex, "保存游标 {Path} 失败", path); }
    }

    private static Dictionary<string, EventLogCursor> CloneEventCursors(Dictionary<string, EventLogCursor> source)
        => source.ToDictionary(kv => kv.Key, kv => new EventLogCursor
        {
            LogName = kv.Value.LogName,
            LastReadUtc = kv.Value.LastReadUtc,
            LastEventRecordId = kv.Value.LastEventRecordId
        });

    private static UlsLogCursor CloneUlsCursor(UlsLogCursor source)
        => new()
        {
            LogFile = source.LogFile,
            Position = source.Position,
            LastReadUtc = source.LastReadUtc,
            LastRecordUtc = source.LastRecordUtc
        };

    private static void ReplaceCursors<T>(Dictionary<string, T> destination, Dictionary<string, T> source)
    {
        destination.Clear();
        foreach (var (key, value) in source) destination[key] = value;
    }

    private static string HashKey(string input)
    {
        using var sha = SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(Encoding.UTF8.GetBytes(input)))
            .Substring(0, 32).ToLowerInvariant();
    }

    private sealed record PersistedAgentIdentity(
        string AgentId, long ServerId, long EnvironmentId, string? Status, DateTime BoundAtUtc);

    private sealed class AgentIdentityException : Exception
    {
        public AgentIdentityException(string message) : base(message) { }
        public AgentIdentityException(string message, Exception innerException) : base(message, innerException) { }
    }
}
