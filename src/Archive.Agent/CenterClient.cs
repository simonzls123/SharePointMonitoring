using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Archive.Core.Scan;

namespace Archive.Agent
{
    /// <summary>领取的任务（解析自 /api/archive/agent/jobs/claim）。</summary>
    public sealed class ClaimedJob
    {
        public long JobId { get; set; }
        public int ClaimVersion { get; set; }
        public string JobType { get; set; } = "";
        public string ArchiveId { get; set; } = "";
        public string? SiteUrl { get; set; }
        public string? OriginalUrl { get; set; }
        public string? FileName { get; set; }
        public long FileLength { get; set; }
        public DateTime? ModifiedTime { get; set; }
        public string? ShortcutUrl { get; set; }
        public string? ConflictMode { get; set; }
        /// <summary>发起人登录名（还原请求人）。中心未下发时为空，Agent 侧回退到服务账号判定。</summary>
        public string? RequestedByLogin { get; set; }
        /// <summary>归档内容 SHA256（中心下发）：Manifest 缺失时用于还原前完整性校验。</summary>
        public string? Sha256 { get; set; }
        /// <summary>归档存储根目录——【由中心配置页下发】，Agent 不再自带；单一真相源。</summary>
        public string? StorageRoot { get; set; }
        public string? StorageBackend { get; set; }
        /// <summary>中心是否启用归档静态加密（PRD v3 R7）。</summary>
        public bool EncryptionEnabled { get; set; }
        public string? RestoreUrlBase { get; set; }
        public string? ShortcutMode { get; set; }
        public string? OpenUrlBase { get; set; }
        /// <summary>占位模式（PRD v3 R8）：ReadOnlyProxy（默认，保原名）/ RecallOnly / RestorePage(旧版 .url)。</summary>
        public string? PlaceholderMode { get; set; }
        // —— 记录路径（2026-09-23）：中心下发的"该条目当初写入的绝对路径" ——
        // 存储根换过之后，老内容可能还在旧根里；按记录路径读，任何 Agent 都能还原，
        // 不再依赖每台机器手工维护 StorageRootFallbacks（现场实测：没配 fallback 的 Agent 连错 3 次 FileNotFound）。
        public string? StoragePath { get; set; }
        public string? ManifestPath { get; set; }
        /// <summary>去重条目的 canonical id 及其记录路径（Agent 按它读 canonical 内容）。</summary>
        public string? DedupCanonicalArchiveId { get; set; }
        public string? DedupCanonicalStoragePath { get; set; }
        public string? DedupCanonicalManifestPath { get; set; }
    }

    /// <summary>
    /// 中心 API 客户端，封装 Archive Agent 协议（设计文档 29.14）。
    /// 不依赖 .NET 8 HttpClient 扩展，所有调用使用 net472 兼容方式。
    /// </summary>
    public sealed class CenterClient : IDisposable, IFastScanCenter
    {
        private readonly HttpClient _http;
        private readonly ArchiveAgentOptions _options;
        private readonly Action<string> _log;
        private static readonly JsonSerializerOptions JsonOpts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };

        public CenterClient(ArchiveAgentOptions options, Action<string>? log = null)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _log = log ?? (_ => { });
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            // 现场缺陷（2026-09-22 实测）：中心回收应用池（约 30 秒）期间，归档 Agent 的**所有循环一起停摆 8.5 分钟**
            // （日志里 07:48:08 → 07:56:53 空档：没有 FastScan、没有领取任务、没有审计采集）。
            // 原因两条叠加：
            //   ① net472 的 ServicePoint 默认 **每主机只允许 2 个并发连接**；
            //   ② HttpClient 默认超时 **100 秒**。
            // 中心回收窗口里有请求挂到 100 秒，把 2 个连接槽占死，心跳/领取/扫描/审计全在排队 → 整体停顿。
            // 加固：放宽每主机连接数 + 关掉 100-Continue 往返 + 缩短单请求超时（各循环本来就会重试）。
            ServicePointManager.DefaultConnectionLimit = 32;
            ServicePointManager.Expect100Continue = false;
            // 必须显式禁用代理：服务器/终端若配置了系统代理，Agent→中心的内网调用会被代理拦截而超时
            // （实测：未禁用时 heartbeat/claim 全部"操作超时"）。与 Access.Collector、OnlineOpen 模块保持一致。
            var handler = new HttpClientHandler { UseProxy = false, UseDefaultCredentials = false, MaxConnectionsPerServer = 32 };
            _http = new HttpClient(handler)
            {
                BaseAddress = new Uri(options.CenterBaseUrl.TrimEnd('/') + "/"),
                // 单请求最长 30 秒：宁可快速失败（下一轮重试），也不要占着连接槽把其它循环拖死
                Timeout = TimeSpan.FromSeconds(30)
            };
            // 令牌必须挂在 DefaultRequestHeaders：POST 走内容头，但 **GET（如拉取策略）此前完全没带令牌** →
            // 中心一律 401 → FastScan 永远拿不到策略（现场 E2E 实测发现：Agent 日志"拉取策略失败 401"）。
            if (!string.IsNullOrWhiteSpace(options.Token))
                _http.DefaultRequestHeaders.TryAddWithoutValidation("X-Agent-Token", options.Token);
        }

        public Task HeartbeatAsync(string status, object[] workers, CancellationToken ct)
        {
            // PRD V1.1 R4 + v3 R6：一次心跳上报 agent 级状态（含机器名/版本/角色/站点集合）+ 全部 worker 槽位
            var payload = new
            {
                agentId = _options.AgentId,
                version = _options.Version,
                machineName = _options.MachineName,
                agentRole = "ARCHIVE",
                status,
                siteUrl = _options.SiteUrl,
                siteUrls = _options.EffectiveSiteUrls(),
                workerLeaseSeconds = _options.WorkerLeaseSeconds,
                workers
            };
            return PostAsync("api/archive/agent/heartbeat", payload, ct);
        }

        public async Task<ClaimedJob?> ClaimAsync(CancellationToken ct)
        {
            // PRD v3 R6：按本机负责的网站集集合领取（单站点时同时带 siteUrl，兼容旧协议与 ConfigMismatch 校验）
            var sites = _options.EffectiveSiteUrls();
            var payload = new
            {
                agentId = _options.AgentId,
                siteUrl = sites.Length == 1 ? sites[0] : null,
                siteUrls = sites,
                leaseSeconds = _options.LeaseSeconds,
                max = 1
            };
            using (var resp = await SendAsync("api/archive/agent/jobs/claim", payload, ct).ConfigureAwait(false))
            {
                if (resp.StatusCode == HttpStatusCode.NoContent) return null;
                // PRD V1.1 R2：中心拒绝——Agent 绑定网站集与登记不一致（配置漂移），记录后按无任务处理
                if (resp.StatusCode == HttpStatusCode.Conflict)
                {
                    _log($"claim 被中心拒绝(409)：Agent 绑定网站集与中心登记不一致，请检查 archiveagent.config.json 的 SiteUrl");
                    return null;
                }
                if (!resp.IsSuccessStatusCode) return null;

                var json = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                using (var doc = JsonDocument.Parse(json))
                {
                    var root = doc.RootElement;
                    var job = new ClaimedJob
                    {
                        JobId = root.GetProperty("jobId").GetInt64(),
                        ClaimVersion = root.TryGetProperty("claimVersion", out var cv) && cv.ValueKind == JsonValueKind.Number ? cv.GetInt32() : 0,
                        JobType = root.GetProperty("jobType").GetString() ?? "",
                        ArchiveId = root.GetProperty("archiveId").GetString() ?? ""
                    };
                    if (root.TryGetProperty("conflictMode", out var cm)) job.ConflictMode = cm.GetString();
                    if (root.TryGetProperty("storageRoot", out var sr)) job.StorageRoot = sr.GetString();
                    if (root.TryGetProperty("storageBackend", out var sb)) job.StorageBackend = sb.GetString();
                    if (root.TryGetProperty("encryptionEnabled", out var ee) && (ee.ValueKind == JsonValueKind.True || ee.ValueKind == JsonValueKind.False))
                        job.EncryptionEnabled = ee.GetBoolean();
                    if (root.TryGetProperty("restoreUrlBase", out var rb)) job.RestoreUrlBase = rb.GetString();
                    if (root.TryGetProperty("shortcutMode", out var sm)) job.ShortcutMode = sm.GetString();
                    if (root.TryGetProperty("openUrlBase", out var ou)) job.OpenUrlBase = ou.GetString();
                    if (root.TryGetProperty("placeholderMode", out var pm)) job.PlaceholderMode = pm.GetString();
                    if (root.TryGetProperty("dedupCanonicalArchiveId", out var dc)) job.DedupCanonicalArchiveId = dc.GetString();
                    if (root.TryGetProperty("dedupCanonicalStoragePath", out var dcs)) job.DedupCanonicalStoragePath = dcs.GetString();
                    if (root.TryGetProperty("dedupCanonicalManifestPath", out var dcm)) job.DedupCanonicalManifestPath = dcm.GetString();
                    if (root.TryGetProperty("item", out var it) && it.ValueKind == JsonValueKind.Object)
                    {
                        if (it.TryGetProperty("siteUrl", out var v)) job.SiteUrl = v.GetString();
                        if (it.TryGetProperty("originalUrl", out v)) job.OriginalUrl = v.GetString();
                        if (it.TryGetProperty("fileName", out v)) job.FileName = v.GetString();
                        if (it.TryGetProperty("fileLength", out v) && v.ValueKind == JsonValueKind.Number) job.FileLength = v.GetInt64();
                        if (it.TryGetProperty("modifiedTime", out v) && v.ValueKind == JsonValueKind.String)
                        {
                            var parsed = v.GetDateTime();
                            // 中心的 datetime2 不带时区（JSON 也无 Z）：必须按 UTC 解释，
                            // 否则与 SharePoint 文件 UTC 修改时间相差一个时区 → 误判 FileChanged（实测 +8 小时）。
                            job.ModifiedTime = parsed.Kind == DateTimeKind.Unspecified
                                ? DateTime.SpecifyKind(parsed, DateTimeKind.Utc)
                                : parsed.ToUniversalTime();
                        }
                        if (it.TryGetProperty("shortcutUrl", out v)) job.ShortcutUrl = v.GetString();
                        // 还原请求人：SOM 版 Agent 用它做"用户对原库权限"复核（PRD v3 R9/R11）
                        if (it.TryGetProperty("requestedByLogin", out v)) job.RequestedByLogin = v.GetString();
                        if (it.TryGetProperty("sha256", out v)) job.Sha256 = v.GetString();
                        if (it.TryGetProperty("storagePath", out v)) job.StoragePath = v.GetString();
                        if (it.TryGetProperty("manifestPath", out v)) job.ManifestPath = v.GetString();
                    }
                    return job;
                }
            }
        }

        public Task CompleteAsync(long jobId, int claimVersion, string? sha256, string? storagePath, string? manifestPath, string? shortcutUrl, string? restoredUrl, CancellationToken ct)
            => PostRequiredAsync("api/archive/agent/jobs/" + jobId + "/complete", new { agentId = _options.AgentId, claimVersion, sha256, storagePath, manifestPath, shortcutUrl, restoredUrl }, ct);

        public Task FailAsync(long jobId, int claimVersion, string errorCode, string? errorMessage, CancellationToken ct)
            => PostRequiredAsync("api/archive/agent/jobs/" + jobId + "/fail", new { agentId = _options.AgentId, claimVersion, errorCode, errorMessage }, ct);

        /// <summary>进度上报：中心会记录进度并顺延租约，避免长任务被其他 Agent 抢占。</summary>
        public Task ProgressAsync(long jobId, int claimVersion, long bytesProcessed, string? note, CancellationToken ct)
            => PostRequiredAsync("api/archive/agent/jobs/" + jobId + "/progress", new { agentId = _options.AgentId, claimVersion, bytesProcessed, note }, ct);

        // —— PRD v3 R4/R5：FastScan（IFastScanCenter 实现）——

        /// <summary>拉取本网站集的启用策略（扫描判定的唯一真相源在中心）。</summary>
        public async Task<IReadOnlyList<AgentPolicySpec>> GetPoliciesAsync(string siteUrl, CancellationToken ct = default)
        {
            var list = new List<AgentPolicySpec>();
            try
            {
                var url = "api/archive/agent/policies?siteUrl=" + Uri.EscapeDataString(siteUrl ?? string.Empty);
                using (var resp = await _http.GetAsync(url, ct).ConfigureAwait(false))
                {
                    if (!resp.IsSuccessStatusCode) { _log($"拉取策略失败 {(int)resp.StatusCode}"); return list; }
                    var json = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                    using (var doc = JsonDocument.Parse(json))
                    {
                        if (!doc.RootElement.TryGetProperty("policies", out var arr) || arr.ValueKind != JsonValueKind.Array)
                            return list;
                        foreach (var p in arr.EnumerateArray())
                        {
                            list.Add(new AgentPolicySpec
                            {
                                PolicyId = p.TryGetProperty("policyId", out var id) && id.ValueKind == JsonValueKind.Number ? id.GetInt64() : 0,
                                Name = Str(p, "name"),
                                ScopeSiteUrl = Str(p, "scopeSiteUrl"),
                                FolderPath = Str(p, "folderPath"),
                                LastModifiedDays = Int(p, "lastModifiedDays"),
                                CreatedDays = Int(p, "createdDays"),
                                MinFileSizeMb = Int(p, "minFileSizeMb"),
                                MaxFileSizeMb = Int(p, "maxFileSizeMb"),
                                IncludeExtensions = Str(p, "includeExtensions"),
                                ExcludePaths = Str(p, "excludePaths"),
                                RequireApproval = Bool(p, "requireApproval") ?? true,
                                AutoArchive = Bool(p, "autoArchive") ?? false
                            });
                        }
                    }
                }
            }
            catch (Exception ex) { _log("拉取策略异常：" + ex.Message); }
            return list;
        }

        /// <summary>
        /// 上报一个网站集的目录树（整片覆盖：中心按 siteUrl 先删后插）。
        /// 用于管理中心"选择归档目录"（2026-09-19 现场口径：要能打开所有网站集的树结构）。
        /// </summary>
        public async Task<bool> PushSiteTreeAsync(SiteTreePush push, CancellationToken ct = default)
        {
            if (push == null || string.IsNullOrWhiteSpace(push.SiteUrl)) return false;
            var payload = new
            {
                agentId = push.AgentId,
                siteUrl = push.SiteUrl,
                sitePath = push.SitePath,
                folders = (push.Folders ?? new List<SiteTreeFolder>()).ConvertAll(f => new
                {
                    path = f.Path, name = f.Name, fileCount = f.FileCount
                })
            };
            try
            {
                using (var resp = await SendAsync("api/archive/agent/tree", payload, ct).ConfigureAwait(false))
                {
                    if (!resp.IsSuccessStatusCode) { _log($"目录树上报失败 {(int)resp.StatusCode}"); return false; }
                    return true;
                }
            }
            catch (Exception ex) { _log("目录树上报异常：" + ex.Message); return false; }
        }

        /// <summary>FastScan 候选批次上报（中心按 runId + 规范化 URL 幂等入库）。</summary>
        public async Task<bool> UploadAsync(FastScanUploadBatch batch, CancellationToken ct = default)
            => await UploadCoreAsync(batch, allowEmpty: false, ct).ConfigureAwait(false);

        /// <summary>
        /// 本轮扫描摘要（允许 items 为空）：把"这个策略这一轮刚扫过"告诉中心，
        /// 中心据此刷新扫描状态/最近扫描时间（否则健康策略会被误判成"扫描停滞"）。
        /// </summary>
        public async Task<bool> ReportScanRoundAsync(FastScanUploadBatch batch, CancellationToken ct = default)
            => await UploadCoreAsync(batch, allowEmpty: true, ct).ConfigureAwait(false);

        private async Task<bool> UploadCoreAsync(FastScanUploadBatch batch, bool allowEmpty, CancellationToken ct)
        {
            if (batch == null) return true;
            if (!allowEmpty && (batch.Items == null || batch.Items.Count == 0)) return true;
            if (batch.Items == null) batch.Items = new List<FastScanCandidate>();
            var items = new List<object>(batch.Items.Count);
            foreach (var c in batch.Items)
                items.Add(new
                {
                    dirName = c.Row.DirName, leafName = c.Row.LeafName, type = c.Row.Type,
                    length = c.Row.Length, modifiedUtc = c.Row.ModifiedUtc, createdUtc = c.Row.CreatedUtc,
                    hitReason = c.Reason
                });
            var payload = new
            {
                agentId = _options.AgentId, runId = batch.RunId.ToString(), siteUrl = batch.SiteUrl,
                policyId = batch.PolicyId, watermarkDirName = batch.WatermarkDirName,
                watermarkLeafName = batch.WatermarkLeafName, items
            };
            try
            {
                using (var resp = await SendAsync("api/archive/agent/scan/fast", payload, ct).ConfigureAwait(false))
                {
                    if (!resp.IsSuccessStatusCode) { _log($"FastScan 上报失败 {(int)resp.StatusCode}"); return false; }
                    return true;
                }
            }
            catch (Exception ex) { _log("FastScan 上报异常：" + ex.Message); return false; }
        }

        /// <summary>SOM 复核结果回传（中心只对 Verified 建任务）。</summary>
        public async Task<bool> SubmitReviewAsync(string runId, IReadOnlyList<FastScanReviewDecision> decisions, CancellationToken ct = default)
        {
            if (decisions == null || decisions.Count == 0) return true;
            var arr = new List<object>(decisions.Count);
            foreach (var d in decisions)
                arr.Add(new { url = d.Url, status = d.Verified ? "Verified" : "Rejected", error = d.Error });
            var payload = new { agentId = _options.AgentId, runId, decisions = arr };
            try
            {
                using (var resp = await SendAsync("api/archive/agent/scan/review", payload, ct).ConfigureAwait(false))
                {
                    if (!resp.IsSuccessStatusCode) { _log($"复核回传失败 {(int)resp.StatusCode}"); return false; }
                    return true;
                }
            }
            catch (Exception ex) { _log("复核回传异常：" + ex.Message); return false; }
        }

        private static string? Str(JsonElement e, string name)
            => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        private static int? Int(JsonElement e, string name)
            => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : (int?)null;

        private static bool? Bool(JsonElement e, string name)
            => e.TryGetProperty(name, out var v) && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False)
                ? v.GetBoolean() : (bool?)null;

        /// <summary>
        /// 上报已带 type 的采集项到中心通用采集端点（复用 /api/ingest/batch 的幂等去重）。
        /// items 为 { type, payload }，支持一批混合 sp_audit（写操作逐条）与 sp_view_access（View 聚合计数）。
        /// 返回是否成功（失败由调用方决定是否推进游标）。
        /// </summary>
        public async Task<bool> UploadIngestAsync(string batchId, object[] items, CancellationToken ct)
        {
            if (items == null || items.Length == 0) return true;
            // 兜底：中心契约 batchId ≤ 64 字符，超长会被 400 拒（宁可截断也要保住 guid 保证幂等键唯一）
            if (!string.IsNullOrEmpty(batchId) && batchId.Length > 64)
            {
                var head = batchId.Substring(0, Math.Min(20, batchId.Length));
                batchId = head + "-" + Guid.NewGuid().ToString("N");
            }
            var batch = new { batchId, agentId = _options.AgentId, items };
            try
            {
                using (var resp = await SendAsync("api/ingest/batch", batch, ct).ConfigureAwait(false))
                {
                    if (!resp.IsSuccessStatusCode) { _log($"上报采集返回 {(int)resp.StatusCode}"); return false; }
                    return true;
                }
            }
            catch (OperationCanceledException) { return false; }
            catch (Exception ex) { _log($"上报采集失败：{ex.Message}"); return false; }
        }

        private async Task PostAsync(string url, object payload, CancellationToken ct)
        {
            try
            {
                using (var resp = await SendAsync(url, payload, ct).ConfigureAwait(false))
                {
                    // 不抛出：失败由调用方决定（心跳/上报失败不中止采集循环），但留痕便于排查
                    if (!resp.IsSuccessStatusCode)
                        _log($"POST {url} 返回 {(int)resp.StatusCode}");
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                _log($"POST {url} 失败：{ex.Message}");
            }
        }

        private async Task PostRequiredAsync(string url, object payload, CancellationToken ct)
        {
            using (var resp = await SendAsync(url, payload, ct).ConfigureAwait(false))
            {
                if (!resp.IsSuccessStatusCode)
                {
                    var body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                    throw new InvalidOperationException($"POST {url} returned {(int)resp.StatusCode}: {body}");
                }
            }
        }

        private async Task<HttpResponseMessage> SendAsync(string url, object payload, CancellationToken ct)
        {
            var json = JsonSerializer.Serialize(payload, JsonOpts);
            var content = new StringContent(json, Encoding.UTF8, "application/json");
            var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = content };
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            return await _http.SendAsync(req, ct).ConfigureAwait(false);
        }

        public void Dispose() => _http.Dispose();
    }
}
