using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Archive.Core.Access;

namespace Access.Collector
{
    /// <summary>把访问汇总推送到中心（/api/archive/agent/access/push，幂等 upsert）。</summary>
    public sealed class CenterAccessClient : IDisposable
    {
        private readonly HttpClient _http;
        private readonly CollectorOptions _options;
        private readonly Action<string> _log;

        public CenterAccessClient(CollectorOptions options, Action<string>? log = null)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _log = log ?? (_ => { });
            _http = new HttpClient { BaseAddress = new Uri(options.CenterBaseUrl.TrimEnd('/') + "/") };
            _http.DefaultRequestHeaders.Add("X-Agent-Token", options.Token);
        }

        public Task<bool> PushAsync(string siteUrl, IReadOnlyList<DocAccessSummary> documents,
            DateTime? watermarkUtc, DateTime? trustedSinceUtc, string? lastError, int batchSize, CancellationToken ct)
            => PushAsync(siteUrl, documents, watermarkUtc, trustedSinceUtc, lastError, batchSize, "IIS", ct);

        /// <summary>
        /// Access.Collector 是独立监控角色，也必须上报服务心跳；否则中心会把已有有效 Token
        /// 的 ARCHIVE 节点一直显示为 Unknown，无法区分“服务停”和“只是没有盘点数据”。
        /// </summary>
        public async Task<bool> PushHeartbeatAsync(CancellationToken ct)
        {
            var payload = new
            {
                agentId = _options.CollectorId,
                serverName = Environment.MachineName,
                agentVersion = typeof(CenterAccessClient).Assembly.GetName().Version?.ToString() ?? "1.0.0",
                serverRole = "ARCHIVE",
                status = "Healthy",
                serviceState = "Running"
            };
            try
            {
                using (var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"))
                using (var resp = await _http.PostAsync("api/agents/heartbeat", content, ct).ConfigureAwait(false))
                {
                    if (resp.IsSuccessStatusCode) return true;
                    var body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                    _log($"心跳失败 {(int)resp.StatusCode}：{Truncate(body, 200)}");
                    return false;
                }
            }
            catch (Exception ex)
            {
                _log($"心跳异常：{ex.Message}");
                return false;
            }
        }

        public async Task<bool> PushAsync(string siteUrl, IReadOnlyList<DocAccessSummary> documents,
            DateTime? watermarkUtc, DateTime? trustedSinceUtc, string? lastError, int batchSize, string source, CancellationToken ct)
        {
            var pushError = lastError;
            if (documents.Count == 0)
                return await PushBatchAsync(siteUrl, new List<object>(), watermarkUtc, trustedSinceUtc, pushError, source, ct).ConfigureAwait(false);

            var size = Math.Max(1, batchSize);
            for (var i = 0; i < documents.Count; i += size)
            {
                var items = new List<object>();
                for (var j = i; j < Math.Min(i + size, documents.Count); j++)
                {
                    var d = documents[j];
                    items.Add(new
                    {
                        docUrl = d.DocUrlNorm,
                        lastAccessUtc = d.LastAccessUtc,
                        lastViewUtc = d.LastViewUtc,
                        lastWriteUtc = d.LastWriteUtc,
                        accessCount30d = d.AccessCount30d,
                        accessCount180d = d.AccessCount180d,
                        accessCount365d = d.AccessCount365d
                    });
                }
                if (!await PushBatchAsync(siteUrl, items, watermarkUtc, trustedSinceUtc, null, source, ct).ConfigureAwait(false))
                    return false;
            }
            return true;
        }

        private async Task<bool> PushBatchAsync(string siteUrl, List<object> items, DateTime? watermarkUtc,
            DateTime? trustedSinceUtc, string? lastError, string source, CancellationToken ct)
        {
            var payload = new
            {
                collectorId = _options.CollectorId, source, siteUrl,
                watermarkUtc, trustedSinceUtc, lastError, items
            };
            try
            {
                using (var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"))
                using (var resp = await _http.PostAsync("api/archive/agent/access/push", content, ct).ConfigureAwait(false))
                {
                    if (!resp.IsSuccessStatusCode)
                    {
                        _log($"推送访问汇总失败 {(int)resp.StatusCode}（site={siteUrl}, items={items.Count}）");
                        return false;
                    }
                    return true;
                }
            }
            catch (Exception ex)
            {
                _log($"推送访问汇总异常（site={siteUrl}）：{ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// 上传农场盘点结果（容量风险数据生产者，中心 /api/agents/inventory）。
        /// 与访问汇总走同一个 Token / HttpClient；幂等 upsert，重复上传不会产生重复行。
        /// </summary>
        public async Task<bool> PushInventoryAsync(FarmInventoryPayload payload, CancellationToken ct)
        {
            try
            {
                var json = JsonSerializer.Serialize(payload);
                using (var content = new StringContent(json, Encoding.UTF8, "application/json"))
                using (var resp = await _http.PostAsync("api/agents/inventory", content, ct).ConfigureAwait(false))
                {
                    var body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                    if (!resp.IsSuccessStatusCode)
                    {
                        _log($"盘点上报失败 {(int)resp.StatusCode}：{Truncate(body, 300)}");
                        return false;
                    }
                    _log($"盘点上报成功：Web 应用 {payload.WebApplications.Count} 个，网站集 {payload.SiteCollections.Count} 个；中心返回 {Truncate(body, 300)}");
                    return true;
                }
            }
            catch (Exception ex)
            {
                _log($"盘点上报异常：{ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Upload an OM platform-health snapshot (Health Analyzer / Timer Job / Search / Cache / WFE).
        /// </summary>
        public async Task<bool> PushPlatformHealthAsync(PlatformHealthPayload payload, CancellationToken ct)
        {
            try
            {
                var json = JsonSerializer.Serialize(payload);
                using (var content = new StringContent(json, Encoding.UTF8, "application/json"))
                using (var resp = await _http.PostAsync("api/agents/platform-health", content, ct).ConfigureAwait(false))
                {
                    var body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                    if (!resp.IsSuccessStatusCode)
                    {
                        _log($"平台健康上报失败 {(int)resp.StatusCode}：{Truncate(body, 300)}");
                        return false;
                    }
                    _log($"平台健康上报成功：machine={payload.MachineName}，中心返回 {Truncate(body, 300)}");
                    return true;
                }
            }
            catch (Exception ex)
            {
                _log($"平台健康上报异常：{ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// 上传"用户级访问热度"（谁在什么时候看了哪个文档 → 中心 sp_view_access）。
        ///
        /// 现场缺口（2026-09-22）：sp_view_access 原来只由 SharePoint 审计 View 事件产生，
        /// 而现场实测直接下载/预览**不产生 View 审计** → "访问热度"页签永久空态。
        /// IIS 日志里有认证用户名，采集器按 用户+文档+天 聚合后推到这里。
        /// **只推本轮新增**（增量）；失败不推进游标，下轮重传（中心按组键累加）。
        /// </summary>
        public async Task<bool> PushViewAccessAsync(string siteUrl, IReadOnlyList<DocUserAccessSummary> items,
            int batchSize, CancellationToken ct)
        {
            if (items == null || items.Count == 0) return true;
            var size = Math.Max(1, batchSize);
            for (var i = 0; i < items.Count; i += size)
            {
                var batch = new List<object>();
                for (var j = i; j < Math.Min(i + size, items.Count); j++)
                {
                    var v = items[j];
                    batch.Add(new
                    {
                        userLogin = v.UserLogin,
                        docUrl = v.DocUrlNorm,
                        accessDate = v.AccessDate,
                        accessCount = v.AccessCount,
                        firstAtUtc = v.FirstAtUtc,
                        lastAtUtc = v.LastAtUtc
                    });
                }
                var payload = new { collectorId = _options.CollectorId, source = "IIS", siteUrl, items = batch };
                try
                {
                    using (var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"))
                    using (var resp = await _http.PostAsync("api/archive/agent/view-access/push", content, ct).ConfigureAwait(false))
                    {
                        var body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                        if (!resp.IsSuccessStatusCode)
                        {
                            _log($"用户级访问热度上报失败 {(int)resp.StatusCode}（site={siteUrl}, items={batch.Count}）：{Truncate(body, 200)}");
                            return false;
                        }
                    }
                }
                catch (Exception ex)
                {
                    _log($"用户级访问热度上报异常（site={siteUrl}）：{ex.Message}");
                    return false;
                }
            }
            _log($"用户级访问热度上报成功：site={siteUrl}，{items.Count} 组（用户+文档+天）");
            return true;
        }

        private static string Truncate(string? text, int max)
            => string.IsNullOrEmpty(text) || text.Length <= max ? (text ?? string.Empty) : text.Substring(0, max);

        public void Dispose() => _http.Dispose();
    }
}
