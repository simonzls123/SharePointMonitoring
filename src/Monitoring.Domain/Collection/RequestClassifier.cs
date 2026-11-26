using Monitoring.Domain.Enums;
using Monitoring.Domain.Models;

namespace Monitoring.Domain.Collection;

/// <summary>请求分类参数。对应设计文档 7.1.4 阈值。</summary>
public sealed class ClassifierOptions
{
    /// <summary>慢请求阈值（毫秒），默认 2000ms（普通页面黄色阈值）。</summary>
    public int SlowThresholdMs { get; set; } = 2000;

    /// <summary>大文件下载阈值（字节），默认 50MB。</summary>
    public long LargeDownloadBytes { get; set; } = 52_428_800;

    public static readonly ClassifierOptions Default = new();
}

/// <summary>
/// IIS 请求分类器。对应设计文档 7.1.4「请求类型识别规则」。
/// 输出主类型 + 标签。主类型按「从具体到一般」的优先级短路匹配。
/// </summary>
public sealed class RequestClassifier
{
    private static readonly string[] StaticExtensions =
    {
        ".js", ".css", ".png", ".jpg", ".jpeg", ".gif", ".ico",
        ".woff", ".woff2", ".svg", ".ttf", ".eot", ".map"
    };

    private static readonly string[] DocumentExtensions =
    {
        ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".pdf",
        ".txt", ".csv", ".rtf", ".one", ".vsd", ".vsdx", ".msg",
        ".zip", ".rar", ".7z", ".bak", ".iso", ".mp4", ".mov", ".avi"
    };

    private static readonly string[] OfficeAgents =
    {
        "office", "microsoft office", "onenote", "word", "excel",
        "powerpoint", "msoffice", "frontpage", "microsoft-webdav", " msword"
    };

    public RequestClassification Classify(IisLogRecord record, ClassifierOptions? options = null)
    {
        options ??= ClassifierOptions.Default;

        var type = ResolveType(record.UriStem);
        var tags = RequestTag.None;

        if (record.BytesSent >= options.LargeDownloadBytes)
            tags |= RequestTag.LargeDownload;

        if (IsOfficeClient(record.UserAgent))
            tags |= RequestTag.OfficeClient;

        // 401 在 SharePoint 集成/协商认证下是握手常态（先 401 再带凭据重发），不计入 4xx 错误，避免污染错误率
        if (record.StatusCode == 401)
            tags |= RequestTag.Auth401;
        if (record.StatusCode is >= 400 and < 500 and not 401)
            tags |= RequestTag.Error4xx;

        if (record.StatusCode is >= 500 and < 600)
            tags |= RequestTag.Error5xx;

        if (record.TimeTakenMs >= options.SlowThresholdMs)
            tags |= RequestTag.SlowRequest;

        if (record.SiteCollectionId is null)
            tags |= RequestTag.UnmappedSite;

        return new RequestClassification(type, tags);
    }

    /// <summary>按优先级短路匹配主类型。</summary>
    internal static RequestType ResolveType(string uriStem)
    {
        if (string.IsNullOrEmpty(uriStem)) return RequestType.Other;
        var s = uriStem.ToLowerInvariant();

        // 1. 搜索（比 REST 更具体）
        if (s.Contains("/_api/search") || s.Contains("searchresults.aspx") || s.Contains("osssearchresults.aspx"))
            return RequestType.Search;

        // 2. CSOM（比 SOAP 更具体）
        if (s.Contains("/_vti_bin/client.svc"))
            return RequestType.CsomApi;

        // 3. REST API
        if (s.Contains("/_api/"))
            return RequestType.RestApi;

        // 4. 其它 _vti_bin SOAP 服务
        if (s.Contains("/_vti_bin/"))
            return RequestType.SoapService;

        // 5. 静态资源（先于页面，避免 /_layouts/15/sp.js 误判为 Page）
        if (HasExtension(s, StaticExtensions))
            return RequestType.Static;

        // 6. 页面
        if (s.EndsWith(".aspx", StringComparison.Ordinal) || s.Contains("/_layouts/"))
            return RequestType.Page;

        // 7. 文档/附件
        if (HasExtension(s, DocumentExtensions))
            return RequestType.Document;

        return RequestType.Other;
    }

    /// <summary>
    /// 识别用户动作（设计文档 7.1.4 扩展）。基于 HTTP 方法 + URL 模式（已对真实 SP2019 日志核实）。
    /// 注意：CSOM/ProcessQuery、REST 写、协同编辑的具体语义在 HTTP body 内，IIS 日志不可见，
    /// 这些只能标到"调用了某端点"的粒度（CsomCall / ApiWrite），无法还原增删改的对象。
    /// </summary>
    public static string ResolveAction(IisLogRecord r)
    {
        var method = (r.Method ?? string.Empty).ToUpperInvariant();
        var s = (r.UriStem ?? string.Empty).ToLowerInvariant();
        var q = (r.UriQuery ?? string.Empty).ToLowerInvariant();

        // WebDAV 方法（资源管理器视图 / Office 直接打开编辑）
        switch (method)
        {
            case "PUT": return "Upload";              // WebDAV 上传/保存
            case "DELETE": return "Delete";
            case "LOCK": case "UNLOCK": return "Lock"; // 独占编辑起止
            case "MOVE": case "COPY": return "MoveCopy";
            case "PROPFIND": case "OPTIONS": case "PROPPATCH": case "MKCOL": return "WebDavBrowse";
        }

        // 强制下载 / 取文件内容
        if (s.Contains("/download.aspx") || s.Contains("/download.ashx")
            || s.EndsWith("/$value", StringComparison.Ordinal) || s.Contains("getfilebyserverrelativeurl"))
            return "Download";

        // 搜索
        if (s.Contains("/_api/search") || s.Contains("searchresults.aspx") || s.Contains("osssearchresults.aspx"))
            return "Search";

        // Project Server（PWA 环境，/_vti_bin/PSI/、ProjectServer.svc）
        if (s.Contains("/_vti_bin/psi/") || s.Contains("projectserver.svc"))
            return "ProjectServerOp";

        // CSOM 批处理（动作在 body，黑盒）
        if (s.Contains("client.svc/processquery")) return "CsomCall";

        // REST 上传文件
        if (s.Contains("/files/add") || s.Contains("/files(") && method == "POST") return "Upload";

        // REST / CSOM 其它调用：POST 视为写调用，GET 视为读调用（都不解析 body）
        if (s.Contains("/_api/") || s.Contains("client.svc") || s.Contains("/_vti_bin/"))
            return method == "POST" ? "ApiWrite" : "ApiRead";

        // 文档/附件直链
        if (HasExtension(s, DocumentExtensions))
            return method == "POST" ? "Upload" : "Download";

        // 静态资源
        if (HasExtension(s, StaticExtensions)) return "Static";

        // 页面浏览
        if (s.EndsWith(".aspx", StringComparison.Ordinal) || s.Contains("/_layouts/"))
            return method == "POST" ? "PagePostback" : "PageView";

        return "Other";
    }

    private static bool HasExtension(string loweredStem, string[] extensions)
    {
        foreach (var ext in extensions)
        {
            if (loweredStem.EndsWith(ext, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    private static bool IsOfficeClient(string? userAgent)
    {
        if (string.IsNullOrEmpty(userAgent)) return false;
        // IIS 日志中 User-Agent 空格被替换为 +
        var ua = userAgent.Replace('+', ' ').ToLowerInvariant();
        foreach (var token in OfficeAgents)
        {
            if (ua.Contains(token)) return true;
        }
        return false;
    }
}
