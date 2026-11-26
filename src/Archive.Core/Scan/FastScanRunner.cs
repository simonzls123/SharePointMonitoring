using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Archive.Core.Abstractions;
using Archive.Core.Models;
using Archive.Core.Open;

namespace Archive.Core.Scan
{
    /// <summary>扫描范围（由 IFastScanSource 解析；内容库连接串只在数据源内部使用）。</summary>
    public sealed class FastScanScope
    {
        public string SiteUrl { get; set; } = string.Empty;
        public Guid SiteId { get; set; }
        public Guid RootWebId { get; set; }
        /// <summary>AllDocs.DirName 前缀（无前导斜杠）。</summary>
        public string RootPath { get; set; } = string.Empty;
        /// <summary>站点是否开启审计（内容库 Sites.AuditFlags ≠ 0）——访问条件可信度用。</summary>
        public long AuditFlags { get; set; }
    }

    /// <summary>
    /// FastScan 数据源：解析范围 + **流式**读 AllDocs 行（真实实现在 Agent 内用 SqlClient）。
    /// 流式是生产必需：单站点可达数十万行（实测最大 358,306 行），
    /// 一次性物化会带来内存与 GC 风险，因此按行回调、由执行器边收边分批落库。
    /// </summary>
    public interface IFastScanSource
    {
        Task<FastScanScope?> ResolveScopeAsync(string siteUrl, CancellationToken ct = default);
        Task ReadRowsAsync(FastScanScope scope, Func<FastScanRow, CancellationToken, Task> onRow, CancellationToken ct = default);
    }

    /// <summary>中心交互（策略下发 / 候选上报 / 复核回传）——由 Agent 的 CenterClient 实现。</summary>
    public interface IFastScanCenter
    {
        Task<IReadOnlyList<AgentPolicySpec>> GetPoliciesAsync(string siteUrl, CancellationToken ct = default);
        Task<bool> UploadAsync(FastScanUploadBatch batch, CancellationToken ct = default);
        /// <summary>
        /// 本轮扫描摘要（允许 items 为空）：中心据此刷新该策略的"最近扫描时间/进度"。
        /// 与 UploadAsync 的区别只在于**空批次也要真发出去** —— 健康策略经常一轮没有任何候选，
        /// 若什么都不发，中心的扫描状态会永远停在 Running，60 分钟后误报「归档扫描停滞」。
        /// </summary>
        Task<bool> ReportScanRoundAsync(FastScanUploadBatch batch, CancellationToken ct = default);
        Task<bool> SubmitReviewAsync(string runId, IReadOnlyList<FastScanReviewDecision> decisions, CancellationToken ct = default);
    }

    /// <summary>中心下发的策略（核心库视图，与 API 契约解耦）。</summary>
    public sealed class AgentPolicySpec
    {
        public long PolicyId { get; set; }
        public string? Name { get; set; }
        public string? ScopeSiteUrl { get; set; }
        public string? FolderPath { get; set; }
        public int? LastModifiedDays { get; set; }
        public int? CreatedDays { get; set; }
        public int? MinFileSizeMb { get; set; }
        public int? MaxFileSizeMb { get; set; }
        public string? IncludeExtensions { get; set; }
        public string? ExcludePaths { get; set; }
        public bool RequireApproval { get; set; } = true;
        public bool AutoArchive { get; set; }
    }

    public sealed class FastScanCandidate
    {
        public FastScanRow Row { get; set; } = new FastScanRow();
        public SharePointFileInfo File { get; set; } = new SharePointFileInfo();
        public string Reason { get; set; } = string.Empty;
    }

    public sealed class FastScanUploadBatch
    {
        public Guid RunId { get; set; }
        public string SiteUrl { get; set; } = string.Empty;
        public long PolicyId { get; set; }
        public string? WatermarkDirName { get; set; }
        public string? WatermarkLeafName { get; set; }
        public IReadOnlyList<FastScanCandidate> Items { get; set; } = new List<FastScanCandidate>();
    }

    public sealed class FastScanReviewDecision
    {
        public string Url { get; set; } = string.Empty;
        public bool Verified { get; set; }
        public string? Error { get; set; }
    }

    public sealed class FastScanRunnerOptions
    {
        /// <summary>单次上报条数（中心侧幂等键 = runId + URL）。</summary>
        public int UploadBatchSize { get; set; } = 500;
        /// <summary>单策略单轮最多入队候选数（防大库一次性爆量）。</summary>
        public int MaxCandidatesPerPolicy { get; set; } = 5000;
        /// <summary>是否在上报后立即用 SOM 复核（R5 闸门；关闭仅用于压测扫描本身）。</summary>
        public bool ReviewAfterUpload { get; set; } = true;
        /// <summary>
        /// 近 N 天修改保护（默认 7，0=不保护）：刚改过的文件不参与归档，避免"用户还在编辑就被搬走"。
        /// 注意：这个值以前是写死的 7，界面上看不到、配置里也改不了 ——
        /// 现场踩坑：往策略目录放一个刚上传的文件，扫描一直"候选=0"，看起来像归档功能坏了。
        /// 现在由 Agent 配置 FastScan.RecentModifyGuardDays 控制，并会在扫描日志里回报被它挡掉的数量。
        /// </summary>
        public int RecentModifyGuardDays { get; set; } = 7;
    }

    public sealed class FastScanRunResult
    {
        public int SitesScanned { get; set; }
        public int RowsRead { get; set; }
        public int Candidates { get; set; }
        public int Uploaded { get; set; }
        public int Verified { get; set; }
        public int Rejected { get; set; }
        public int PoliciesProcessed { get; set; }
        /// <summary>被"近 N 天修改保护"挡掉的文件数（可见性：解释为什么候选=0）。</summary>
        public int SkippedByRecentModifyGuard { get; set; }
        /// <summary>被识别为"归档占位"直接挡在上报之前的文件数（省掉无效上报；大站上数量可观）。</summary>
        public int SkippedAsPlaceholder { get; set; }
        public List<string> Errors { get; } = new List<string>();
        public bool Ok => Errors.Count == 0;
    }

    /// <summary>
    /// FastScan 执行器（PRD v3 R4/R5）：DB 快速发现 → 条件判定 → 分批上报 → SOM 复核回传。
    /// 关键不变量：**只有复核通过的文件才会在中心侧变成 archive_item/archive_job**，
    /// 因此本类即便扫描出错/复核失败，也绝不会导致删除源文件。
    /// </summary>
    public sealed class FastScanRunner
    {
        /// <summary>占位探测读取的字节数（占位内容第一行就是魔术头，32 字节足够）。</summary>
        private const int PlaceholderProbeBytes = 32;

        /// <summary>占位文件体积上限：超过这个大小就不可能是我们的占位，别浪费一次文件头读取。</summary>
        private const long PlaceholderMaxBytes = 64 * 1024;

        private readonly IFastScanSource _source;
        private readonly IFastScanCenter _center;
        private readonly ISharePointGateway _gateway;
        private readonly FastScanRunnerOptions _options;
        private readonly IClock _clock;

        public FastScanRunner(IFastScanSource source, IFastScanCenter center, ISharePointGateway gateway,
            FastScanRunnerOptions? options = null, IClock? clock = null)
        {
            _source = source ?? throw new ArgumentNullException(nameof(source));
            _center = center ?? throw new ArgumentNullException(nameof(center));
            _gateway = gateway ?? throw new ArgumentNullException(nameof(gateway));
            _options = options ?? new FastScanRunnerOptions();
            _clock = clock ?? new SystemClock();
        }

        public async Task<FastScanRunResult> RunOnceAsync(IEnumerable<string> siteUrls, CancellationToken ct = default)
        {
            var result = new FastScanRunResult();
            var sites = (siteUrls ?? Enumerable.Empty<string>())
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => s.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            foreach (var site in sites)
            {
                if (ct.IsCancellationRequested) break;
                try { await RunSiteAsync(site, result, ct).ConfigureAwait(false); }
                catch (Exception ex) { result.Errors.Add(site + ": " + ex.Message); }
            }
            return result;
        }

        private async Task RunSiteAsync(string site, FastScanRunResult result, CancellationToken ct)
        {
            var policies = await _center.GetPoliciesAsync(site, ct).ConfigureAwait(false);
            if (policies == null || policies.Count == 0) return;

            var scope = await _source.ResolveScopeAsync(site, ct).ConfigureAwait(false);
            if (scope == null) { result.Errors.Add("无法解析扫描范围: " + site); return; }

            result.SitesScanned++;
            var now = _clock.UtcNow;
            var states = new List<PolicyState>(policies.Count);
            foreach (var p in policies) states.Add(new PolicyState(p, ToSpec(p, site), Guid.NewGuid()));
            result.PoliciesProcessed += states.Count;

            // 单遍流式扫描：一行只从库里读一次，同时对全部策略判定；候选按策略缓冲、到批量即上报并复核。
            await _source.ReadRowsAsync(scope, async (row, rowCt) =>
            {
                result.RowsRead++;
                SharePointFileInfo? file = null;
                var cap = _options.MaxCandidatesPerPolicy;
                foreach (var st in states)
                {
                    if (st.Done) continue;
                    if (cap > 0 && st.Uploaded + st.Buffer.Count >= cap) { st.Done = true; continue; }

                    file ??= FastScanMatcher.ToFileInfo(site, scope.RootWebId, row);
                    if (file == null) return;
                    var reason = FastScanMatcher.Evaluate(file, st.Spec, now);
                    // 记录本策略见到的最后一个行（做"本轮扫描摘要"的水位用；与上传批次的水位语义一致）
                    st.LastDirName = row.DirName;
                    st.LastLeafName = row.LeafName;
                    st.SawAnyRow = true;
                    if (reason == null)
                    {
                        // 可见性：区分"策略不匹配"与"被近 N 天修改保护挡住"，否则现场只看到"候选=0"无法定位
                        var guard = _options.RecentModifyGuardDays;
                        if (guard > 0 && (now - file.ModifiedUtc).TotalDays < guard)
                            result.SkippedByRecentModifyGuard++;
                        continue;
                    }

                    // 占位前置过滤（省带宽）：归档留下的同名占位约 500 字节，扫描按扩展名会命中。
                    // 复核阶段本来就会拒绝它，但那时**已经上报了**。大站上占位可能占候选的绝大多数，
                    // 所以对"体积小到可能是占位"的文件在读行阶段就先探一次文件头，命中直接不入选。
                    // 真正的权威判定仍在复核阶段（这道只是省流量，不改变正确性）。
                    if (file.Length > 0 && file.Length <= PlaceholderMaxBytes)
                    {
                        var probe = await DetectPlaceholderAsync(site, file.ServerRelativeUrl, rowCt).ConfigureAwait(false);
                        if (probe != null)
                        {
                            result.SkippedAsPlaceholder++;
                            continue;
                        }
                    }

                    st.Buffer.Add(new FastScanCandidate { Row = row, File = file, Reason = reason });
                    result.Candidates++;
                    if (st.Buffer.Count >= Math.Max(1, _options.UploadBatchSize))
                        await FlushAsync(site, st, result, rowCt).ConfigureAwait(false);
                    if (cap > 0 && st.Uploaded + st.Buffer.Count >= cap)
                    {
                        if (st.Buffer.Count > 0) await FlushAsync(site, st, result, rowCt).ConfigureAwait(false);
                        st.Done = true;
                    }
                }
            }, ct).ConfigureAwait(false);

            foreach (var st in states)
                if (st.Buffer.Count > 0)
                    await FlushAsync(site, st, result, ct).ConfigureAwait(false);

            // 本轮扫描摘要（items 可以为空）：中心据此把该策略的扫描状态/最近扫描时间刷新为"刚刚扫过"。
            // 为什么必须发：健康策略经常一轮下来**没有任何候选**（没新文件），原来就完全不联系中心 →
            // 中心的状态永远停在 Running、"已运行时长"一直涨 → 60 分钟后误报「归档扫描停滞」
            // （现场 2026-09-22：策略 56/57/62 三条假告警就是这个原因）。
            // 反过来，Agent 真停了不再上报后，时间自然变旧，到阈值才报警 —— 这才是该规则的本意。
            foreach (var st in states)
            {
                if (ct.IsCancellationRequested) break;
                if (!st.SawAnyRow) continue;   // 该策略在本站点一条都没扫到（路径不匹配）→ 不上报，避免假进度
                try
                {
                    var summary = new FastScanUploadBatch
                    {
                        RunId = st.RunId,
                        SiteUrl = site,
                        PolicyId = st.Policy.PolicyId,
                        WatermarkDirName = st.LastDirName,
                        WatermarkLeafName = st.LastLeafName,
                        Items = new List<FastScanCandidate>()
                    };
                    if (!await _center.ReportScanRoundAsync(summary, ct).ConfigureAwait(false))
                        result.Errors.Add($"扫描摘要上报失败：policy={st.Policy.PolicyId}");
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { result.Errors.Add($"扫描摘要异常：policy={st.Policy.PolicyId} {ex.Message}"); }
            }
        }

        /// <summary>把某策略的候选缓冲落库（上报），并按需执行 SOM 复核回传。</summary>
        private async Task FlushAsync(string site, PolicyState st, FastScanRunResult result, CancellationToken ct)
        {
            var batch = st.Buffer.ToList();
            st.Buffer.Clear();
            if (batch.Count == 0) return;

            var payload = new FastScanUploadBatch
            {
                RunId = st.RunId, SiteUrl = site, PolicyId = st.Policy.PolicyId,
                WatermarkDirName = batch[0].Row.DirName,
                WatermarkLeafName = batch[batch.Count - 1].Row.LeafName,
                Items = batch
            };
            if (!await _center.UploadAsync(payload, ct).ConfigureAwait(false))
            {
                result.Errors.Add($"候选上报失败：policy={st.Policy.PolicyId} batch={batch.Count}");
                st.Done = true;   // 上报失败：本策略本轮停止继续收集，避免刷错误
                return;
            }
            st.Uploaded += batch.Count;
            result.Uploaded += batch.Count;

            if (!_options.ReviewAfterUpload) return;
            var decisions = new List<FastScanReviewDecision>(batch.Count);
            foreach (var candidate in batch)
            {
                var decision = await ReviewAsync(site, candidate, ct).ConfigureAwait(false);
                decisions.Add(decision);
                if (decision.Verified) result.Verified++; else result.Rejected++;
            }
            if (!await _center.SubmitReviewAsync(st.RunId.ToString(), decisions, ct).ConfigureAwait(false))
                result.Errors.Add($"复核回传失败：policy={st.Policy.PolicyId} batch={batch.Count}");
        }

        /// <summary>单策略在本轮的扫描状态（缓冲、已上报数、是否终止）。</summary>
        private sealed class PolicyState
        {
            public PolicyState(AgentPolicySpec policy, ArchivePolicySpec spec, Guid runId)
            { Policy = policy; Spec = spec; RunId = runId; }
            public AgentPolicySpec Policy { get; }
            public ArchivePolicySpec Spec { get; }
            public Guid RunId { get; }
            public List<FastScanCandidate> Buffer { get; } = new List<FastScanCandidate>();
            public int Uploaded { get; set; }
            public bool Done { get; set; }
            /// <summary>本策略本轮是否扫到过行（用于判断"要不要发扫描摘要"）。</summary>
            public bool SawAnyRow { get; set; }
            public string? LastDirName { get; set; }
            public string? LastLeafName { get; set; }
        }

        /// <summary>SOM 复核（R5 闸门）：存在性、大小/修改时间未变、未签出/锁定/受保护。</summary>
        private async Task<FastScanReviewDecision> ReviewAsync(string site, FastScanCandidate candidate, CancellationToken ct)
        {
            var url = candidate.File.ServerRelativeUrl;
            SharePointFileInfo? info;
            try { info = await _gateway.GetFileInfoAsync(site, url, ct).ConfigureAwait(false); }
            catch (Exception ex) { return new FastScanReviewDecision { Url = url, Verified = false, Error = "复核异常：" + ex.Message }; }

            if (info == null) return Reject(url, "文件不存在（扫描后已被移动/删除）");
            if (candidate.File.Length > 0 && info.Length != candidate.File.Length)
                return Reject(url, "扫描后大小已变化");
            if (candidate.File.ModifiedUtc != default &&
                Math.Abs((info.ModifiedUtc - candidate.File.ModifiedUtc).TotalSeconds) > 1)
                return Reject(url, "扫描后修改时间已变化");
            if (info.IsExcludable) return Reject(url, "签出/锁定/受保护");

            // 占位识别（2026-09-22 现场严重缺陷）：归档后原路径留下的是**同名占位**（保原名+扩展名，
            // 内容以 [SPS-ARCHIVED-V1] 开头、约 500 字节）。扫描按扩展名会把它当普通文档再命中，
            // 于是系统把自己的占位又归档了一遍 —— 现场实测产生了 506/497 字节的"归档文档"，
            // 而且这条新记录比还原记录更新，打开时反而把**空壳**当正文返回。
            // 这里读文件头做权威判定（占位内容有魔术头），命中即拒绝当候选。
            var placeholderReason = await DetectPlaceholderAsync(site, url, ct).ConfigureAwait(false);
            if (placeholderReason != null) return Reject(url, placeholderReason);

            return new FastScanReviewDecision { Url = url, Verified = true };
        }

        /// <summary>
        /// 读文件头判断"这是不是我们自己写的归档占位"。返回 null 表示不是占位。
        /// 只读前 <see cref="PlaceholderProbeBytes"/> 字节，读完立刻释放流（大文件也不会真下载）。
        /// </summary>
        private async Task<string?> DetectPlaceholderAsync(string site, string url, CancellationToken ct)
        {
            Stream? stream = null;
            try
            {
                stream = await _gateway.OpenReadAsync(site, url, ct).ConfigureAwait(false);
                if (stream == null || !stream.CanRead) return null;
                var buffer = new byte[PlaceholderProbeBytes];
                var read = 0;
                while (read < buffer.Length)
                {
                    var n = await stream.ReadAsync(buffer, read, buffer.Length - read, ct).ConfigureAwait(false);
                    if (n <= 0) break;
                    read += n;
                }
                if (read <= 0) return null;
                var head = System.Text.Encoding.UTF8.GetString(buffer, 0, read);
                return ArchivePlaceholderPlan.LooksLikePlaceholder(head)
                    ? "已归档占位（内容含 " + ArchivePlaceholderPlan.MagicHeader + " 标记），跳过"
                    : null;
            }
            catch (OperationCanceledException) { throw; }
            catch
            {
                // 读不到内容（权限/占用等）不阻断扫描：交给既有的大小/时间闸门判定。
                return null;
            }
            finally
            {
                stream?.Dispose();
            }
        }

        private static FastScanReviewDecision Reject(string url, string reason)
            => new FastScanReviewDecision { Url = url, Verified = false, Error = reason };

        /// <summary>中心策略 → 扫描判定规格（与 API/Worker 两处 ToSpec 保持同一语义）。</summary>
    internal ArchivePolicySpec ToSpec(AgentPolicySpec p, string siteUrl)
        {
            var sitePath = FastScanPath.SitePath(p.ScopeSiteUrl is { Length: > 0 } ? p.ScopeSiteUrl : siteUrl);
            var folder = string.IsNullOrWhiteSpace(p.FolderPath)
                ? sitePath
                : (p.FolderPath!.StartsWith("/", StringComparison.Ordinal)
                    ? p.FolderPath!
                    : sitePath.TrimEnd('/') + "/" + p.FolderPath);

            var ext = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(p.IncludeExtensions))
                foreach (var e in p.IncludeExtensions!.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
                    ext.Add(e.Trim().StartsWith(".", StringComparison.Ordinal) ? e.Trim() : "." + e.Trim());

            var excl = string.IsNullOrWhiteSpace(p.ExcludePaths)
                ? new List<string>()
                : p.ExcludePaths!.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).ToList();

            return new ArchivePolicySpec
            {
                PolicyId = p.PolicyId,
                ScopeSiteUrl = p.ScopeSiteUrl is { Length: > 0 } ? p.ScopeSiteUrl! : siteUrl,
                FolderServerRelativeUrl = folder,
                ListServerRelativeUrl = folder,
                LastModifiedDays = p.LastModifiedDays,
                CreatedDays = p.CreatedDays,
                MinFileSizeBytes = (long)(p.MinFileSizeMb ?? 0) * 1024 * 1024,
                MaxFileSizeBytes = (long)(p.MaxFileSizeMb ?? 0) * 1024 * 1024,
                IncludeExtensions = ext,
                ExcludePaths = excl,
                ExcludeProtected = true,
                ExcludeSystemPaths = true,
                // 由 Agent 配置（FastScan.RecentModifyGuardDays）控制；旧版本这里写死 7，界面/配置都看不到
                RecentModifyGuardDays = _options.RecentModifyGuardDays
            };
        }

    }
}
