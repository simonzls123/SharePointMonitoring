using System;
using System.Text;

namespace Archive.Core.Access
{
    /// <summary>
    /// 访问记录的 URL 归一化（PRD v3 R3）：把 SPAudit 的 DocLocation、IIS 的 cs-uri-stem
    /// 与 archive_item.original_url 归一到同一个键，才能做"按文档的访问热度"关联。
    /// 规则：取路径（丢 scheme/host/query/fragment）→ URL 解码 → 反斜杠转正斜杠 →
    /// 折叠重复斜杠 → 去尾斜杠 → 统一小写（与 url_hash 的 LOWER() 语义一致）。
    /// </summary>
    public static class AccessUrlNormalizer
    {
        public static string Normalize(string? url)
        {
            if (string.IsNullOrWhiteSpace(url)) return string.Empty;
            var s = url!.Trim();

            // 绝对 URL → 只取路径
            if (Uri.TryCreate(s, UriKind.Absolute, out var abs) && (abs.Scheme == Uri.UriSchemeHttp || abs.Scheme == Uri.UriSchemeHttps))
                s = abs.AbsolutePath;
            else
            {
                var q = s.IndexOf('?');
                if (q >= 0) s = s.Substring(0, q);
                var h = s.IndexOf('#');
                if (h >= 0) s = s.Substring(0, h);
            }

            s = s.Replace('\\', '/');
            // 现场事故（2026-09-22）：IIS 日志里的 cs-uri-stem 会把路径中的空格记成 `+`
            // （实测 SharePoint 302 之后的请求记为 /sites/ArchTest01/Shared+Documents/acc-a.docx），
            // 而 Uri.UnescapeDataString **不会**把 `+` 还原成空格 —— 于是访问记录落成
            // `/sites/.../shared+documents/...`，与归档项/候选的键 `/sites/.../shared documents/...`
            // 永远对不上：一个"刚被访问过"的文档在访问热度判定里看起来是"从未访问"，会被错误归档。
            //
            // 顺序很重要：**先**把裸 `+` 当空格，**再**做 UnescapeDataString，
            // 这样真正的字面加号（`%2B`）仍然还原成 `+`，不会被误伤。
            s = s.Replace('+', ' ');
            try { s = Uri.UnescapeDataString(s); } catch { /* 非法转义保持原样 */ }

            var sb = new StringBuilder(s.Length);
            var lastSlash = false;
            foreach (var c in s)
            {
                if (c == '/')
                {
                    if (lastSlash) continue;
                    lastSlash = true;
                }
                else lastSlash = false;
                sb.Append(c);
            }
            var path = sb.ToString().Trim();
            if (path.Length == 0) return string.Empty;
            if (path[0] != '/') path = "/" + path;
            if (path.Length > 1) path = path.TrimEnd('/');
            return path.ToLowerInvariant();
        }

        /// <summary>从站点 URL 取站点路径（用于把 web 相对路径补全为 server-relative）。</summary>
        public static string SitePath(string? siteUrl)
        {
            if (string.IsNullOrWhiteSpace(siteUrl)) return string.Empty;
            var s = siteUrl!.Trim();
            if (Uri.TryCreate(s, UriKind.Absolute, out var abs)) return Normalize(abs.AbsolutePath);
            return Normalize(s);
        }

        /// <summary>
        /// 把 IIS/审计里的路径补全为 server-relative 规范键：已是 /sites/... 直接用；
        /// web 相对（如 /Shared Documents/a.docx）则拼站点路径。
        /// </summary>
        public static string NormalizeForSite(string? siteUrl, string? url)
        {
            var norm = Normalize(url);
            if (norm.Length == 0) return string.Empty;
            var sitePath = SitePath(siteUrl);
            if (sitePath.Length == 0 || sitePath == "/") return norm;
            if (norm.StartsWith(sitePath + "/", StringComparison.Ordinal)) return norm;
            return Normalize(sitePath + norm);
        }
    }
}
