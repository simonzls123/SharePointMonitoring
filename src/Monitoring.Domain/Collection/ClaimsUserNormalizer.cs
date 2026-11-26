namespace Monitoring.Domain.Collection;

/// <summary>
/// SharePoint 声明编码用户名归一化（设计文档 7.1.2 扩展）。
/// 经典 Windows 集成认证站点的 cs-username 是干净的 DOMAIN\user；
/// 而声明认证（Claims，SP2013+ 默认）站点的 cs-username 形如：
///   i:0#.w|domain\user        （Windows 声明）
///   0#.w|domain\user
///   i:0#.f|membershipprovider|user   （表单 FBA）
///   i:05.t|trustedprovider|user@host （SAML/ADFS）
///   c:0(.s|true               （其它声明）
/// 真实登录标识在最后一个 '|' 之后。不归一化会把同一用户当成两个账号、按用户聚合全乱。
/// </summary>
public static class ClaimsUserNormalizer
{
    /// <summary>剥离声明前缀，返回 DOMAIN\user（或 SAML 场景的 user@host）。空/匿名('-')返回 null。</summary>
    public static string? Normalize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw == "-") return null;

        var value = raw.Trim();

        // 取最后一个 '|' 之后的部分（声明编码的登录标识位）
        var bar = value.LastIndexOf('|');
        if (bar >= 0 && bar < value.Length - 1)
            value = value.Substring(bar + 1);

        value = value.Trim();
        return value.Length == 0 ? null : value;
    }

    /// <summary>是否为声明编码格式（用于诊断/统计被归一化的比例）。</summary>
    public static bool IsClaimsEncoded(string? raw)
        => !string.IsNullOrEmpty(raw) && raw.Contains('|') &&
           (raw.StartsWith("i:", StringComparison.Ordinal) || raw.StartsWith("c:", StringComparison.Ordinal)
            || raw.StartsWith("0#", StringComparison.Ordinal) || raw.StartsWith("0!", StringComparison.Ordinal));
}
