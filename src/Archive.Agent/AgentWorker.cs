using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Archive.Core;
using Archive.Core.Abstractions;
using Archive.Core.Jobs;
using Archive.Core.Models;
using Archive.Core.Scan;
using Archive.Core.Scheduling;
using Archive.Core.SharePoint;
using Archive.Core.Storage;

namespace Archive.Agent
{
    /// <summary>
    /// Archive Agent 主循环：心跳（agent + worker 槽位）→ 领取任务 → 调用 Archive.Core 执行归档/还原 → 上报完成/失败。
    /// PRD V1.1：
    ///   R1  每个网站集一个独立 Agent 进程（配置 SiteUrl 绑定，claim 按 site 路由）；
    ///   R3  每 worker 槽独立 gateway 实例（SOM 对象线程不安全，禁止跨槽共享）——多线程加速归档；
    ///   R4  worker 级心跳：≥5s 合并上报全部槽位状态，中心端租约过期判"心跳中断"。
    /// 通过 SHAREPOINT_SOM 编译符号在生产 Farm 服务器切换到 SharePoint Server Object Model；
    /// 默认 .NET Framework 4.7.2 + 本地文件模拟网关，便于 CI/开发测试。
    /// </summary>
    public sealed class AgentWorker
    {
        private readonly ArchiveAgentOptions _options;
        private readonly CenterClient _center;
        private readonly ArchiveRunnerOptions _runnerOptions;
        private readonly RetryPolicy _retry;
        private readonly Action<string> _log;
        private readonly IClock _clock = new SystemClock();
        private readonly SlotState[] _slots;
        private readonly ExecutionWindow _window;
        private readonly RunBudget _budget;
        private readonly object _runLock = new object();
        private DateTime _runStartedUtc = DateTime.UtcNow;
        private int _runFiles;
        private long _runBytes;
        private bool _wasWindowOpen = true;

        /// <summary>worker 槽位运行状态（心跳上报数据源；lock 保护跨线程读写）。</summary>
        private sealed class SlotState
        {
            public string Status = "Idle";          // Idle / Claiming / Running
            public long? CurrentJobId;
            public long ProcessedBytes;
            public long? BytesPerSecond;
            public DateTime? LastProgressAtUtc;      // 吞吐估算用
            public int SuccessCount;
            public int FailureCount;
            public string? LastError;
            public readonly object Lock = new object();
        }

        public AgentWorker(ArchiveAgentOptions options, CenterClient center, Action<string>? log = null)
        {
            _options = options;
            _center = center;
            _log = log ?? (_ => { });
            // 存储不在构造期固定——每个任务用中心 claim 下发的 StorageRoot 现建（单一真相源 = 中心配置页）
            _runnerOptions = new ArchiveRunnerOptions
            {
                BufferSize = Math.Max(4096, _options.BufferSize),
                MaxBytesPerSecond = _options.MaxBytesPerSecond,
                VerifyAfterCommit = _options.VerifyAfterCommit,
                ProgressIntervalBytes = Math.Max(0, _options.ProgressIntervalBytes)
            };
            _retry = new RetryPolicy { MaxRetries = _options.MaxRetries };
            _window = ExecutionWindow.Parse(_options.ExecutionWindow);
            _budget = RunBudget.FromOptions(_options.MaxBatchFilesPerRun, _options.MaxBatchBytesPerRun, _options.MaxRunMinutes);
            // PRD v3 R6：进程级并发上限（MaxConcurrentJobs 0=按 WorkerSlots）与槽位数取小
            var slots = Math.Max(1, _options.WorkerSlots);
            if (_options.MaxConcurrentJobs > 0) slots = Math.Min(slots, Math.Max(1, _options.MaxConcurrentJobs));
            _slots = new SlotState[slots];
            for (var i = 0; i < slots; i++) _slots[i] = new SlotState();
        }

        public static ISharePointGateway CreateGateway(ArchiveAgentOptions options)
        {
#if SHAREPOINT_SOM
            // 生产构建：使用 SharePoint Server Object Model。在 Farm 服务器编译时启用。
            return new SomSharePointGateway();
#else
            return new LocalFileSharePointGateway(options.SharePointRoot);
#endif
        }

        public async Task RunAsync(CancellationToken ct)
        {
            var slots = _slots.Length;
            var sites = _options.EffectiveSiteUrls();
            _log($"Archive.Agent 启动，AgentId={_options.AgentId}，MachineName={_options.MachineName}，Sites=[{string.Join(", ", sites)}]，FarmId={_options.FarmId}，WorkerSlots={slots}，VerifyAfterCommit={_runnerOptions.VerifyAfterCommit}，存储=由中心配置页下发(claim)");
            if (sites.Length == 0)
                _log("警告：未配置 SiteUrls/SiteUrl——本 Agent 不领取任何任务（一机一 Agent，需声明本机负责的网站集）");
            else if (sites.Length > 1)
                _log($"一机一 Agent 多网站集模式：本机负责 {sites.Length} 个网站集，进程内 {slots} 个 worker 槽并发执行");
            if (!_window.IsUnrestricted)
                _log($"执行窗口：{_options.ExecutionWindow}（窗口外不领取任务）");
            if (_window.ParseError != null)
                _log($"警告：执行窗口配置无法解析（{_window.ParseError}），按全天执行");
            _log($"单轮护栏：文件数={_options.MaxBatchFilesPerRun} 容量={_options.MaxBatchBytesPerRun} 字节 时长={_options.MaxRunMinutes} 分钟（0=不限）");
            if (_options.Token == ArchiveAgentOptions.DemoToken)
                _log("警告：当前使用演示 Token（demo-agent-token），生产环境必须在 archiveagent.config.json 配置专属 Token");

            var tasks = new List<Task> { RunHeartbeatLoopAsync(ct) };
            if (_options.EnableAuditCollection) tasks.Add(RunAuditLoopAsync(ct));
            if (_options.FastScan.Enabled) tasks.Add(RunFastScanLoopAsync(ct));
            if (_options.SiteTree != null && _options.SiteTree.Enabled) tasks.Add(RunSiteTreeLoopAsync(ct));
            for (var i = 1; i <= slots; i++)
                tasks.Add(RunJobLoopAsync(i, ct));

            try { await Task.WhenAll(tasks).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }

        /// <summary>
        /// 心跳循环（PRD V1.1 R4）：按 HeartbeatIntervalSeconds（默认 5s）上报 agent 级状态 +
        /// 全部 worker 槽位状态（一次调用合并，避免 N 次请求）；失败只记录不阻塞任务执行。
        /// </summary>
        private async Task RunHeartbeatLoopAsync(CancellationToken ct)
        {
            var interval = TimeSpan.FromSeconds(Math.Max(5, _options.HeartbeatIntervalSeconds));
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var workers = new object[_slots.Length];
                    for (var i = 0; i < _slots.Length; i++)
                    {
                        var s = _slots[i];
                        lock (s.Lock)
                        {
                            workers[i] = new
                            {
                                slot = i + 1,
                                status = s.Status,
                                currentJobId = s.CurrentJobId,
                                processedBytes = s.ProcessedBytes,
                                bytesPerSecond = s.BytesPerSecond,
                                successCount = s.SuccessCount,
                                failureCount = s.FailureCount,
                                lastError = s.LastError
                            };
                        }
                    }
                    await _center.HeartbeatAsync("Online", workers, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (Exception ex) { _log("心跳上报失败：" + ex.Message); }

                try { await Task.Delay(interval, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            }
        }

        /// <summary>
        /// 是否允许领取任务（PRD v3 R6）：执行窗口 + 单轮护栏。
        /// 窗口关闭→开启时重置单轮计数（每个执行窗口算一轮）。
        /// </summary>
        private bool CanClaim(out string reason, out TimeSpan wait)
        {
            var now = DateTime.Now;
            var open = _window.IsOpen(now);
            lock (_runLock)
            {
                if (!open && _wasWindowOpen)
                {
                    _wasWindowOpen = false;
                }
                else if (open && !_wasWindowOpen)
                {
                    // 新窗口开始 → 重置本轮预算
                    _runStartedUtc = DateTime.UtcNow;
                    _runFiles = 0;
                    _runBytes = 0;
                    _wasWindowOpen = true;
                }
            }
            if (!open)
            {
                reason = $"当前不在执行窗口（{_options.ExecutionWindow}）";
                wait = _window.TimeUntilNextOpen(now);
                if (wait <= TimeSpan.Zero || wait > TimeSpan.FromHours(1)) wait = TimeSpan.FromMinutes(5);
                return false;
            }

            string? exhausted;
            lock (_runLock)
                exhausted = _budget.Explain(_runFiles, _runBytes, _runStartedUtc, DateTime.UtcNow);
            if (exhausted != null)
            {
                // 本轮已超标：等到下一个窗口（或 15 分钟后再检查一次）
                reason = exhausted + "，本轮到量";
                wait = _window.IsUnrestricted ? TimeSpan.FromMinutes(15) : _window.TimeUntilNextOpen(now);
                if (wait <= TimeSpan.Zero || wait > TimeSpan.FromHours(1)) wait = TimeSpan.FromMinutes(15);
                return false;
            }

            reason = string.Empty;
            wait = TimeSpan.Zero;
            return true;
        }

        /// <summary>记录一个已完成任务，用于单轮护栏统计。</summary>
        private void RecordCompleted(ClaimedJob job, SlotState state, long bytesBefore)
        {
            var bytes = job.FileLength > 0 ? job.FileLength : Math.Max(0, state.ProcessedBytes - bytesBefore);
            if (string.Equals(job.JobType, "Restore", StringComparison.OrdinalIgnoreCase)) return;   // 护栏只约束归档轮次
            lock (_runLock)
            {
                _runFiles++;
                _runBytes += Math.Max(0, bytes);
            }
        }

        private async Task RunJobLoopAsync(int slot, CancellationToken ct)
        {
            var state = _slots[slot - 1];
            // PRD V1.1 R3：每 worker 槽独立 gateway 实例——SOM 对象（SPSite/SPWeb/SPFile）线程不安全，
            // 多槽并发执行时禁止共享同一个 gateway（原共享 _gateway 在 WorkerSlots>1 下存在竞态）。
            var gateway = CreateGateway(_options);
            // PRD v3 R6：未声明网站集的 Agent 拒绝领取（旧版行为是空 siteUrl 走全局池，会错领其他站点任务）
            var hasSites = _options.EffectiveSiteUrls().Length > 0;
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    if (!hasSites)
                    {
                        lock (state.Lock) { state.Status = "Idle"; state.CurrentJobId = null; }
                        await Task.Delay(TimeSpan.FromSeconds(Math.Max(5, _options.PollIntervalSeconds)), ct).ConfigureAwait(false);
                        continue;
                    }
                    // PRD v3 R6：执行窗口 + 单轮护栏（窗口外/超额时不领取任务）
                    if (!CanClaim(out var blockedReason, out var wait))
                    {
                        lock (state.Lock) { state.Status = "Idle"; state.CurrentJobId = null; }
                        _log($"工作槽 {slot} 暂停领取：{blockedReason}（等待 {wait.TotalSeconds:F0}s）");
                        await Task.Delay(wait, ct).ConfigureAwait(false);
                        continue;
                    }
                    lock (state.Lock) { state.Status = "Claiming"; }
                    var job = await _center.ClaimAsync(ct).ConfigureAwait(false);
                    if (job != null)
                    {
                        lock (state.Lock)
                        {
                            state.Status = "Running";
                            state.CurrentJobId = job.JobId;
                            state.ProcessedBytes = 0;
                            state.BytesPerSecond = null;
                            state.LastError = null;
                        }
                        _log($"工作槽 {slot} 领取任务 #{job.JobId} [{job.JobType}] {job.FileName}");
                        var bytesBefore = state.ProcessedBytes;
                        await ExecuteAsync(gateway, job, state, ct).ConfigureAwait(false);
                        RecordCompleted(job, state, bytesBefore);
                        continue;
                    }
                    lock (state.Lock) { state.Status = "Idle"; state.CurrentJobId = null; }
                    // 现场缺陷（2026-09-23 第二农场）：原来只在"领到任务"时才清 LastError，
                    // 于是一次网络抖动（中心不可达那 20 分钟）留下的错误会一直挂在中心界面上，
                    // 哪怕之后一整天都正常轮询。语义应为"当前是否还在出错"：
                    // 轮询成功（没抛异常）就清零，历史失败仍由 FailureCount 累计。
                    lock (state.Lock) { state.LastError = null; }
                }
                // 现场缺陷（2026-09-22，生产级演练实测）：`TaskCanceledException`（HttpClient 30s 超时）
                // 也是 OperationCanceledException —— 原来这一句会把**一次 HTTP 超时**当成"服务停机"，
                // 直接 break 掉整个工作槽循环（且不打日志），心跳/FastScan 照常跑、但**再也不领取任务**：
                // 实测 job #23751 从 14:47 一直 ArchivePending，直到 14:53 手动重启服务才恢复。
                // 正确判定：只有**本循环的令牌真的被取消**（服务停止）才退出；其它取消按异常处理、继续轮询。
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    lock (state.Lock)
                    {
                        state.LastError = ex.Message;
                        state.FailureCount++;
                        state.Status = "Idle";
                        state.CurrentJobId = null;
                    }
                    _log($"工作槽 {slot} 异常：" + ex.Message);
                }

                try { await Task.Delay(TimeSpan.FromSeconds(Math.Max(5, _options.PollIntervalSeconds)), ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            }
        }

        /// <summary>SharePoint 审计日志采集后台循环。</summary>
        /// <summary>
        /// FastScan 循环（PRD v3 R4/R5）：周期性执行
        /// "内容库快速发现 → 条件判定 → 分批上报 → SOM 复核回传"。
        /// 失败只记录日志，不影响归档/还原任务执行；复核通过的文件才会在中心侧变成归档任务。
        /// </summary>
        private async Task RunFastScanLoopAsync(CancellationToken ct)
        {
            var sites = _options.EffectiveSiteUrls();
            var interval = TimeSpan.FromSeconds(Math.Max(60, _options.FastScan.IntervalSeconds));
            var runnerOptions = new FastScanRunnerOptions
            {
                UploadBatchSize = Math.Max(1, _options.FastScan.UploadBatchSize),
                MaxCandidatesPerPolicy = Math.Max(0, _options.FastScan.MaxCandidatesPerPolicy),
                // 近 N 天修改保护：由配置控制（0=不保护），默认 7 保持既有安全语义
                RecentModifyGuardDays = Math.Max(0, _options.FastScan.RecentModifyGuardDays),
                ReviewAfterUpload = true
            };
            var source = new SqlFastScanSource(_options.FastScan, _log);
            var runner = new FastScanRunner(source, _center, CreateGateway(_options), runnerOptions, _clock);

            while (!ct.IsCancellationRequested)
            {
                try
                {
                    if (sites.Length > 0)
                    {
                        var result = await runner.RunOnceAsync(sites, ct).ConfigureAwait(false);
                        _log($"FastScan 完成：站点={result.SitesScanned} 行={result.RowsRead} 候选={result.Candidates} " +
                             $"上报={result.Uploaded} 复核通过={result.Verified} 拒绝={result.Rejected}" +
                             // 把"被近 N 天修改保护挡掉"的数量也报出来：否则现场只看到"候选=0"无从定位
                             (result.SkippedByRecentModifyGuard > 0
                                 ? $" 近{_options.FastScan.RecentModifyGuardDays}天修改保护跳过={result.SkippedByRecentModifyGuard}"
                                 : string.Empty) +
                             // 占位前置过滤掉的数量（原来会先上报再被拒，白跑一趟网络）
                             (result.SkippedAsPlaceholder > 0
                                 ? $" 已归档占位跳过={result.SkippedAsPlaceholder}"
                                 : string.Empty) +
                             (result.Errors.Count > 0 ? " 错误=" + string.Join(" | ", result.Errors) : string.Empty));
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (Exception ex) { _log("FastScan 异常：" + ex.Message); }

                try { await Task.Delay(interval, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            }
        }

        /// <summary>
        /// 网站集目录树采集循环（2026-09-19 新增）：管理中心"选择归档目录"要能看到**所有网站集**的目录树。
        /// 默认关闭；开启后先立即采一轮，再按 SiteTree.IntervalSeconds 周期采集。失败只记日志，不影响归档。
        /// </summary>
        private async Task RunSiteTreeLoopAsync(CancellationToken ct)
        {
            var opt = _options.SiteTree ?? new SiteTreeOptions();
            var interval = TimeSpan.FromSeconds(Math.Max(300, opt.IntervalSeconds));
            var collector = new SiteTreeCollector(_options, _center, _log);
            _log("目录树采集启用：间隔=" + (int)interval.TotalSeconds + "s，上限站点=" + opt.MaxSites + "，单站点目录上限=" + opt.MaxFoldersPerSite);
            while (!ct.IsCancellationRequested)
            {
                try { await collector.CollectOnceAsync(ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (Exception ex) { _log("目录树采集循环异常：" + ex.Message); }
                try { await Task.Delay(interval, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            }
        }

        private async Task RunAuditLoopAsync(CancellationToken ct)
        {
            var collector = new AuditLogCollector(CreateGateway(_options), _center, _options, _log);
            _log($"审计采集启用，站点数={_options.AuditSiteUrls.Length}，间隔={_options.AuditIntervalSeconds}s");
            while (!ct.IsCancellationRequested)
            {
                try { await collector.CollectOnceAsync(_clock.UtcNow, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (Exception ex) { _log("审计采集循环异常：" + ex.Message); }

                try { await Task.Delay(TimeSpan.FromSeconds(Math.Max(15, _options.AuditIntervalSeconds)), ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            }
        }

        private async Task ExecuteAsync(ISharePointGateway gateway, ClaimedJob job, SlotState state, CancellationToken ct)
        {
            _log($"领取任务 #{job.JobId} {job.JobType} {job.ArchiveId}");
            await _center.ProgressAsync(job.JobId, job.ClaimVersion, 0, $"开始执行 {job.FileName}", ct).ConfigureAwait(false);

            // 存储位置完全由中心配置页下发；Agent 不再有自己的 StorageRoot。缺失则中止并回报，绝不写到本地兜底路径。
            if (string.IsNullOrWhiteSpace(job.StorageRoot))
            {
                await _center.FailAsync(job.JobId, job.ClaimVersion, "NoStorageConfig", "中心未下发归档存储路径，请在「归档与还原 → 编辑存储设置」配置存储根目录", ct).ConfigureAwait(false);
                _log($"任务 #{job.JobId} 中止：中心未配置存储根目录(StorageRoot)");
                lock (state.Lock) { state.FailureCount++; state.Status = "Idle"; state.CurrentJobId = null; }
                return;
            }
            // PRD v3 R7：按中心下发的后端 + 加密开关决定写入方案；不支持的组合必须失败，绝不静默降级
            var plan = ArchiveStoragePlan.Resolve(job.StorageBackend, job.EncryptionEnabled,
                !string.IsNullOrWhiteSpace(_options.EncryptionKey));
            var planError = ArchiveStoragePlan.ErrorCode(plan);
            if (planError != null)
            {
                await _center.FailAsync(job.JobId, job.ClaimVersion, planError, ArchiveStoragePlan.ErrorMessage(plan), ct).ConfigureAwait(false);
                _log($"任务 #{job.JobId} 中止：{planError} - {ArchiveStoragePlan.ErrorMessage(plan)}");
                lock (state.Lock) { state.FailureCount++; state.LastError = planError; state.Status = "Idle"; state.CurrentJobId = null; }
                return;
            }
            // 回退根目录：老归档可能还躺在 Agent 本机的旧存储根里（换共享存储之前归档的文件）。
            IArchiveStorage storage = new LocalArchiveStorage(job.StorageRoot, _options.StorageRootFallbacks);
            // 2026-09-23：优先按"中心下发的记录路径"读（含去重条目的 canonical），
            // 这样存储根换过之后，没配 StorageRootFallbacks 的 Agent 也能还原老归档
            // —— 现场实测：没有这条时，该类 Agent 会连报 3 次 FileNotFound（归档文件或清单不存在）。
            if (storage is LocalArchiveStorage localStorage)
            {
                localStorage.RegisterExplicitPath(job.ArchiveId, job.StoragePath, job.ManifestPath);
                if (!string.IsNullOrWhiteSpace(job.DedupCanonicalArchiveId))
                    localStorage.RegisterExplicitPath(job.DedupCanonicalArchiveId,
                        job.DedupCanonicalStoragePath, job.DedupCanonicalManifestPath);
            }
            if (plan == ArchiveStoragePlanAction.LocalEncrypted)
                storage = new EncryptingArchiveStorage(storage, EncryptingArchiveStorage.DeriveKey(_options.EncryptionKey!));
            _log($"任务 #{job.JobId} 使用中心下发存储：{job.StorageRoot}（后端={job.StorageBackend ?? "Local"}，加密={(plan == ArchiveStoragePlanAction.LocalEncrypted ? "开" : "关")}）");

            JobOutcome outcome;
            if (string.Equals(job.JobType, "Archive", StringComparison.OrdinalIgnoreCase))
            {
                var runner = new ArchiveJobRunner(gateway, storage, _clock, CreateRunnerOptions(job, state));
                var work = new ArchiveWorkItem
                {
                    ArchiveId = job.ArchiveId,
                    FarmId = _options.FarmId,
                    SiteUrl = job.SiteUrl ?? "",
                    ServerRelativeUrl = job.OriginalUrl ?? "",
                    ListServerRelativeUrl = DirOf(job.OriginalUrl),
                    FileName = job.FileName ?? "",
                    ExpectedLength = job.FileLength,
                    ExpectedModifiedUtc = job.ModifiedTime ?? default,
                    RestoreUrlBase = string.IsNullOrWhiteSpace(job.RestoreUrlBase) ? "https://monitor.contoso.local/archive/restore" : job.RestoreUrlBase,
                    ShortcutMode = string.IsNullOrWhiteSpace(job.ShortcutMode) ? "RestorePage" : job.ShortcutMode,
                    PlaceholderMode = string.IsNullOrWhiteSpace(job.PlaceholderMode) ? "ReadOnlyProxy" : job.PlaceholderMode!,
                    OpenUrlBase = job.OpenUrlBase
                };
                outcome = await _retry.ExecuteAsync((attempt, c) => runner.RunArchiveAsync(work, c), null, ct).ConfigureAwait(false);
            }
            else if (string.Equals(job.JobType, "RemovePlaceholder", StringComparison.OrdinalIgnoreCase))
            {
                // 到期处置后清理 SharePoint 占位（中心进程删不到真实 SP 文件，必须由农场 Agent 用 SOM 删）。
                // 幂等：占位已经不在了也算成功（可能被人工先删了）。
                if (string.IsNullOrWhiteSpace(job.ShortcutUrl))
                {
                    outcome = JobOutcome.Ok(ArchiveItemStatus.Disposed);
                }
                else
                {
                    try
                    {
                        await gateway.RemoveShortcutAsync(job.SiteUrl ?? "", job.ShortcutUrl!, ct).ConfigureAwait(false);
                        _log($"任务 #{job.JobId} 已删除占位 {job.ShortcutUrl}");
                        outcome = JobOutcome.Ok(ArchiveItemStatus.Disposed);
                    }
                    catch (Exception ex)
                    {
                        _log($"任务 #{job.JobId} 删除占位失败：{ex.Message}");
                        outcome = JobOutcome.Fail(ArchiveResultCode.FileNotFound,
                            "占位删除失败：" + ex.Message, ArchiveItemStatus.Disposed);
                    }
                }
            }
            else
            {
                var runner = new RestoreJobRunner(gateway, storage, _clock, CreateRunnerOptions(job, state));
                var work = new RestoreWorkItem
                {
                    ArchiveId = job.ArchiveId,
                    TargetSiteUrl = job.SiteUrl ?? "",
                    TargetServerRelativeUrl = job.OriginalUrl ?? "",
                    // 优先用中心下发的"还原请求人"（SOM 版会用它复核用户对原库的权限）；
                    // 中心未下发时回退 AgentId（旧中心兼容）——网关对不可解析的登录名会退化为检查服务账号权限。
                    RequestedByLogin = string.IsNullOrWhiteSpace(job.RequestedByLogin) ? _options.AgentId : job.RequestedByLogin!,
                    ShortcutUrl = job.ShortcutUrl,
                    // Manifest 缺失时用它兜底校验（中心 archive_item.sha256）
                    ExpectedSha256 = job.Sha256,
                    ConflictMode = ParseConflict(job.ConflictMode)
                };
                outcome = await _retry.ExecuteAsync((attempt, c) => runner.RunRestoreAsync(work, c), null, ct).ConfigureAwait(false);
            }

            if (outcome.Success)
            {
                await _center.CompleteAsync(job.JobId, job.ClaimVersion, outcome.Sha256, outcome.StoragePath, outcome.ManifestPath, outcome.ShortcutUrl, outcome.RestoredServerRelativeUrl, ct).ConfigureAwait(false);
                _log($"任务 #{job.JobId} 成功 → {outcome.NewStatus}");
                lock (state.Lock) { state.SuccessCount++; }
            }
            else
            {
                await _center.FailAsync(job.JobId, job.ClaimVersion, outcome.Code.ToString(), outcome.Message, ct).ConfigureAwait(false);
                _log($"任务 #{job.JobId} 失败 [{outcome.Code}] {outcome.Message}");
                lock (state.Lock) { state.FailureCount++; state.LastError = outcome.Message; }
            }
            lock (state.Lock) { state.Status = "Idle"; state.CurrentJobId = null; }
        }

        private ArchiveRunnerOptions CreateRunnerOptions(ClaimedJob job, SlotState state)
            => new ArchiveRunnerOptions
            {
                BufferSize = _runnerOptions.BufferSize,
                MaxBytesPerSecond = _runnerOptions.MaxBytesPerSecond,
                VerifyAfterCommit = _runnerOptions.VerifyAfterCommit,
                ProgressIntervalBytes = _runnerOptions.ProgressIntervalBytes,
                ProgressReporter = (bytes, c) =>
                {
                    // 槽状态同步更新（心跳上报数据源）：按两次进度上报差值/时间差估算吞吐
                    lock (state.Lock)
                    {
                        var nowUtc = _clock.UtcNow;
                        if (state.LastProgressAtUtc.HasValue && state.LastProgressAtUtc.Value < nowUtc)
                        {
                            var elapsed = (nowUtc - state.LastProgressAtUtc.Value).TotalSeconds;
                            if (elapsed > 0 && bytes >= state.ProcessedBytes)
                                state.BytesPerSecond = (long)((bytes - state.ProcessedBytes) / elapsed);
                        }
                        state.ProcessedBytes = bytes;
                        state.LastProgressAtUtc = nowUtc;
                    }
                    return _center.ProgressAsync(job.JobId, job.ClaimVersion, bytes, $"已处理 {bytes} bytes", c);
                }
            };

        private static string DirOf(string? url)
        {
            if (string.IsNullOrEmpty(url)) return "";
            var i = url.LastIndexOf('/');
            return i > 0 ? url.Substring(0, i) : url;
        }

        private static ConflictMode ParseConflict(string? s)
        {
            if (Enum.TryParse<ConflictMode>(s, true, out var m)) return m;
            return ConflictMode.Rename;
        }
    }
}
