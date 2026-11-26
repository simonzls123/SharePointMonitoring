using Monitoring.Domain.Enums;

namespace Monitoring.Domain.Models;

/// <summary>
/// 解析自一行 IIS W3C 日志的请求记录。字段对应设计文档 7.1.2「必须开启的 IIS W3C 字段」。
/// </summary>
public sealed class IisLogRecord
{
    /// <summary>请求时间（UTC，由 date + time 合成）。</summary>
    public DateTime RequestTimeUtc { get; set; }

    /// <summary>服务端 IP（s-ip）。</summary>
    public string? ServerIp { get; set; }

    /// <summary>HTTP 方法（cs-method）。</summary>
    public string Method { get; set; } = string.Empty;

    /// <summary>Host 头（cs-host），用于映射 Web Application。</summary>
    public string Host { get; set; } = string.Empty;

    /// <summary>请求路径（cs-uri-stem），用于识别 Site 和 API 类型。</summary>
    public string UriStem { get; set; } = string.Empty;

    /// <summary>查询参数（cs-uri-query）。默认建议脱敏，仅用于请求归类。</summary>
    public string? UriQuery { get; set; }

    /// <summary>端口（s-port）。</summary>
    public int? Port { get; set; }

    /// <summary>登录用户（cs-username）。默认建议 hash 脱敏。</summary>
    public string? Username { get; set; }

    /// <summary>客户端 IP（c-ip）。默认建议 hash 脱敏。</summary>
    public string? ClientIp { get; set; }

    /// <summary>User-Agent（cs-user-agent）。</summary>
    public string? UserAgent { get; set; }

    /// <summary>来源页（cs(Referer)）。用于追溯导航链路、区分直接访问与页内跳转。</summary>
    public string? Referer { get; set; }

    /// <summary>识别出的用户动作（RequestClassifier.ResolveAction）：Download/Upload/Delete/Search/PageView 等。</summary>
    public string? Action { get; set; }

    /// <summary>HTTP 主状态码（sc-status）。</summary>
    public int StatusCode { get; set; }

    /// <summary>IIS 子状态（sc-substatus）。</summary>
    public int SubStatus { get; set; }

    /// <summary>Windows 状态（sc-win32-status）。</summary>
    public long Win32Status { get; set; }

    /// <summary>响应大小，字节（sc-bytes）。</summary>
    public long BytesSent { get; set; }

    /// <summary>请求大小，字节（cs-bytes）。</summary>
    public long BytesReceived { get; set; }

    /// <summary>请求耗时，毫秒（time-taken）。</summary>
    public int TimeTakenMs { get; set; }

    /// <summary>命中的 Site Collection 主键，未映射为 null。</summary>
    public long? SiteCollectionId { get; set; }

    /// <summary>命中 Site 所属 Web Application 主键。</summary>
    public long? WebApplicationId { get; set; }

    /// <summary>请求分类结果（主类型 + 标签）。</summary>
    public RequestClassification? Classification { get; set; }
}

/// <summary>
/// 请求分类结果。对应设计文档 7.1.4「请求分类采用主类型 + 标签模型」。
/// </summary>
public readonly record struct RequestClassification(RequestType Type, RequestTag Tags)
{
    public bool HasTag(RequestTag tag) => (Tags & tag) == tag;

    /// <summary>是否应纳入页面/API 分位统计。排除静态、大文件下载等（见 7.1.4）。</summary>
    public bool IsCountableForPercentile =>
        Type is not (RequestType.Static)
        && !HasTag(RequestTag.LargeDownload)
        && !HasTag(RequestTag.Auth401);
}

/// <summary>
/// Site Collection 归属识别所需的引用信息。对应设计文档 7.1.5。
/// </summary>
public sealed class SiteCollectionRef
{
    public long SiteCollectionId { get; init; }

    /// <summary>Host，例如 sp.contoso.local。</summary>
    public string Host { get; init; } = string.Empty;

    /// <summary>URL Path，例如 /sites/finance。根站点为 "/"。</summary>
    public string Path { get; init; } = "/";

    /// <summary>所属 Web Application 主键。</summary>
    public long? WebApplicationId { get; init; }
}
