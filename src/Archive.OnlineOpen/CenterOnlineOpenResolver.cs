using System;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Archive.Core.Open;

namespace Archive.OnlineOpen
{
    /// <summary>调用中心 online-open/resolve 判定"该 URL 是否已归档"。</summary>
    public sealed class CenterOnlineOpenResolver : IOnlineOpenResolver, IDisposable
    {
        private readonly HttpClient _http;

        public CenterOnlineOpenResolver(OnlineOpenConfig config)
        {
            // 必须显式禁用代理：农场服务器若配置了系统代理，内部调用中心会走代理并失败
            // （实测：不禁用时解析失败 → 模块一律放行 → GET 拿到占位内容、PUT 直接成功）。
            var handler = new HttpClientHandler { UseProxy = false, UseDefaultCredentials = false };
            _http = new HttpClient(handler)
            {
                BaseAddress = new Uri(config.CenterBaseUrl.TrimEnd('/') + "/"),
                Timeout = TimeSpan.FromSeconds(Math.Max(1, config.TimeoutSeconds))
            };
            if (!string.IsNullOrWhiteSpace(config.AgentToken)) _http.DefaultRequestHeaders.Add("X-Agent-Token", config.AgentToken);
        }

        public async Task<OnlineOpenTarget?> ResolveAsync(string? siteUrl, string url, CancellationToken ct = default)
        {
            var request = "api/archive/online-open/resolve?siteUrl=" + Uri.EscapeDataString(siteUrl ?? string.Empty)
                          + "&url=" + Uri.EscapeDataString(url ?? string.Empty);
            using (var resp = await _http.GetAsync(request, ct).ConfigureAwait(false))
            {
                if (!resp.IsSuccessStatusCode) return null;
                var json = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                using (var doc = JsonDocument.Parse(json))
                {
                    var root = doc.RootElement;
                    if (!root.TryGetProperty("archived", out var a) || a.ValueKind != JsonValueKind.True) return null;
                    return new OnlineOpenTarget
                    {
                        ArchiveId = root.TryGetProperty("archiveId", out var id) ? id.GetString() ?? string.Empty : string.Empty,
                        FileName = root.TryGetProperty("fileName", out var fn) ? fn.GetString() : null,
                        Length = root.TryGetProperty("length", out var len) && len.ValueKind == JsonValueKind.Number ? len.GetInt64() : 0,
                        Sha256 = root.TryGetProperty("sha256", out var sha) ? sha.GetString() : null
                    };
                }
            }
        }

        public void Dispose() => _http.Dispose();
    }
}
