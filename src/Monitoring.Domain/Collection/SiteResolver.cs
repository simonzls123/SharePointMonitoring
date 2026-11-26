using Monitoring.Domain.Models;

namespace Monitoring.Domain.Collection;

/// <summary>
/// Site Collection 归属识别。对应设计文档 7.1.5。
/// 按 cs-host 找 Web Application，再用 Site Collection URL 从长到短做最长前缀匹配。
/// 例如 /sites/finance/sub1/doc.aspx 应识别为 /sites/finance 而非 /sites。
/// </summary>
public sealed class SiteResolver
{
    private readonly Dictionary<string, List<SiteCollectionRef>> _byHost;
    /// <summary>全部"非根"站点（按 Path 长度降序），用于 cs-host 未命中时的路径兜底匹配。</summary>
    private readonly List<SiteCollectionRef> _byPathFallback = new();

    public SiteResolver(IEnumerable<SiteCollectionRef> sites)
    {
        if (sites is null) throw new ArgumentNullException(nameof(sites));

        _byHost = new Dictionary<string, List<SiteCollectionRef>>(StringComparer.OrdinalIgnoreCase);

        foreach (var site in sites)
        {
            var host = NormalizeHost(site.Host);
            if (!_byHost.TryGetValue(host, out var list))
            {
                list = new List<SiteCollectionRef>();
                _byHost[host] = list;
            }

            list.Add(new SiteCollectionRef
            {
                SiteCollectionId = site.SiteCollectionId,
                Host = host,
                Path = NormalizePath(site.Path),
                WebApplicationId = site.WebApplicationId
            });
        }

        // 每个 host 内按 Path 长度降序，保证最长前缀优先命中
        foreach (var list in _byHost.Values)
        {
            list.Sort((a, b) => b.Path.Length.CompareTo(a.Path.Length));
        }

        // 路径兜底表：只收"非根"站点。根站点（Path="/"）匹配该 host 下所有请求，
        // 放进兜底表会把"任何未登记 host 的请求"全算到根站点上，属于错误归属。
        foreach (var list in _byHost.Values)
        {
            foreach (var s in list)
            {
                if (s.Path.Length > 1) _byPathFallback.Add(s);
            }
        }
        _byPathFallback.Sort((a, b) => b.Path.Length.CompareTo(a.Path.Length));
    }

    /// <summary>识别请求所属 Site Collection 主键，未命中返回 null。</summary>
    public long? Resolve(string host, string uriStem) => ResolveRef(host, uriStem)?.SiteCollectionId;

    /// <summary>识别请求所属 Site Collection 完整引用（含所属 Web Application），未命中返回 null。</summary>
    public SiteCollectionRef? ResolveRef(string host, string uriStem)
    {
        var normalizedHost = NormalizeHost(host);
        if (_byHost.TryGetValue(normalizedHost, out var candidates))
        {
            var path = NormalizePath(uriStem);
            foreach (var site in candidates)
            {
                if (IsUnder(path, site.Path)) return site;
            }
            return null;
        }

        // —— 路径兜底（现场缺陷，2026-09-22）——
        // IIS 日志里的 cs-host 是**实际请求用的地址**，而站点登记的是 AAM 主机名。
        // 现场实测：用户/客户端用 IP（http://192.0.2.3/…）或改名后的 AAM 访问时，
        // cs-host 与登记的 Host 不同 → 按 host 查不到 → site_collection_id = NULL
        // → 流量/慢请求维度的归属与评分全废（实测 1834 行请求汇总里 1790 行 site_collection_id 为 NULL）。
        // 由于同一农场内站点路径（/sites/xxx）唯一，这里按"最长路径前缀"兜底归属；
        // 若最长路径同时命中多个不同站点（同名路径存在于多个 Web 应用），视为歧义、返回 null，绝不乱归属。
        var requestPath = NormalizePath(uriStem);
        SiteCollectionRef? best = null;
        var ambiguous = false;
        foreach (var site in _byPathFallback)
        {
            if (!IsUnder(requestPath, site.Path)) continue;
            if (best == null) { best = site; continue; }
            if (site.Path.Length == best.Path.Length && site.SiteCollectionId != best.SiteCollectionId)
            {
                ambiguous = true;   // 同长度的不同站点 → 歧义
                break;
            }
            break;                  // 已按长度降序，第一个即最长
        }
        return ambiguous ? null : best;
    }

    /// <summary>就地设置记录的 SiteCollectionId 与 WebApplicationId。</summary>
    public void ResolveInto(IisLogRecord record)
    {
        var site = ResolveRef(record.Host, record.UriStem);
        record.SiteCollectionId = site?.SiteCollectionId;
        record.WebApplicationId = site?.WebApplicationId;
    }

    /// <summary>判断请求路径是否归属于某 Site 路径，处理路径边界（避免 /sites/finance 误匹配 /sites/financial）。</summary>
    internal static bool IsUnder(string requestPath, string sitePath)
    {
        if (sitePath == "/") return true; // 根站点匹配该 host 下所有请求
        if (requestPath.Equals(sitePath, StringComparison.OrdinalIgnoreCase)) return true;
        return requestPath.StartsWith(sitePath + "/", StringComparison.OrdinalIgnoreCase);
    }

    internal static string NormalizeHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return string.Empty;
        var h = host.Trim();
        var colon = h.IndexOf(':');   // 去掉可能的端口
        if (colon > 0) h = h.Substring(0, colon);
        return h.ToLowerInvariant();
    }

    internal static string NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "/";
        var p = path.Trim();
        if (p.Length > 1 && p.EndsWith("/", StringComparison.Ordinal))
            p = p.TrimEnd('/');
        return p.Length == 0 ? "/" : p;
    }
}
