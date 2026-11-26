using System.Text;
using System.Text.Json;

namespace Monitoring.Api.Services;

/// <summary>
/// 与独立 DocPreview 服务（PRD v3.1）对接的配置。
/// 本中心在这里扮演 PRD 里的"业务系统"：提供带票据的读流 URL（+ 可选的写回 URL），
/// DocPreview 负责取流、体检、老格式转换、渲染与审计。
/// </summary>
public sealed class DocPreviewOptions
{
    public bool Enabled { get; set; } = true;

    /// <summary>DocPreview 服务地址，例如 http://192.0.2.3:8080。</summary>
    public string BaseUrl { get; set; } = "";

    /// <summary>DocPreview 侧配置的 X-Api-Key（标识"归档中心"这个调用方）。</summary>
    public string ApiKey { get; set; } = "";

    /// <summary>
    /// **DocPreview 服务端**访问本中心时用的地址（不是浏览器地址）。
    /// 例如 DocPreview 与中心同机时用 http://192.0.2.3:5000。
    /// </summary>
    public string PublicBaseUrl { get; set; } = "";

    /// <summary>是否允许 edit：编辑后由 DocPreview 回写到本中心的写回接口。</summary>
    public bool EditEnabled { get; set; } = true;

    public int SessionTtlSeconds { get; set; } = 1800;

    /// <summary>单次写回内容上限（字节），默认 300MB。</summary>
    public long MaxWriteBackBytes { get; set; } = 314_572_800;
}

public sealed record DocPreviewSessionResult(
    bool Ok, string? ViewerUrl, string? FastViewerUrl, string? EditorUrl,
    string? Token, string? Error, string? Raw);

/// <summary>归档中心 → DocPreview 的会话创建客户端（PRD §3.1/§3.4）。</summary>
public sealed class ArchiveDocPreviewClient
{
    private readonly HttpClient _http;
    private readonly DocPreviewOptions _opt;
    private readonly ILogger<ArchiveDocPreviewClient> _log;

    public ArchiveDocPreviewClient(HttpClient http, Microsoft.Extensions.Options.IOptions<DocPreviewOptions> opt,
        ILogger<ArchiveDocPreviewClient> log)
    {
        _http = http;
        _opt = opt.Value;
        _log = log;
    }

    public DocPreviewOptions Options => _opt;

    public bool Enabled => _opt.Enabled
        && !string.IsNullOrWhiteSpace(_opt.BaseUrl)
        && !string.IsNullOrWhiteSpace(_opt.ApiKey)
        && !string.IsNullOrWhiteSpace(_opt.PublicBaseUrl);

    public async Task<DocPreviewSessionResult> CreateSessionAsync(
        string name, string readUrl, string? writeUrl, string user, string mode, CancellationToken ct)
    {
        if (!Enabled)
            return new DocPreviewSessionResult(false, null, null, null, null,
                "未配置 DocPreview（需要 DocPreview:Enabled=true 且 BaseUrl/ApiKey/PublicBaseUrl 齐全）", null);

        var payload = new Dictionary<string, object?>
        {
            ["name"] = name,
            ["readUrl"] = readUrl,
            ["user"] = user,
            ["mode"] = mode,
            ["ttlSeconds"] = _opt.SessionTtlSeconds
        };
        if (!string.IsNullOrWhiteSpace(writeUrl)) payload["writeUrl"] = writeUrl;

        var url = _opt.BaseUrl.TrimEnd('/') + "/api/sessions";
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        request.Headers.TryAddWithoutValidation("X-Api-Key", _opt.ApiKey);

        try
        {
            using var response = await _http.SendAsync(request, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
            {
                _log.LogWarning("创建 DocPreview 会话失败：HTTP {Status} {Body}", (int)response.StatusCode, Truncate(body, 300));
                return new DocPreviewSessionResult(false, null, null, null, null,
                    $"DocPreview 返回 {(int)response.StatusCode}：{Truncate(body, 300)}", body);
            }

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var viewer = Absolute(GetString(root, "viewerUrl"));
            var fastViewer = Absolute(GetString(root, "fastViewerUrl"));
            var editor = Absolute(GetString(root, "editorUrl"));
            var token = GetString(root, "token");
            return new DocPreviewSessionResult(true, viewer, fastViewer, editor, token, null, body);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "调用 DocPreview 失败：{Url}", url);
            return new DocPreviewSessionResult(false, null, null, null, null,
                "调用 DocPreview 失败：" + ex.Message, null);
        }
    }

    private static string? GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>DocPreview 返回的是相对路径（含它自己的 PathBase），这里补成绝对地址给浏览器用。</summary>
    private string? Absolute(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        if (Uri.TryCreate(path, UriKind.Absolute, out var abs)) return abs.ToString();
        return _opt.BaseUrl.TrimEnd('/') + "/" + path!.TrimStart('/');
    }

    private static string Truncate(string? s, int max) =>
        string.IsNullOrEmpty(s) ? "" : (s.Length <= max ? s : s[..max]);
}
