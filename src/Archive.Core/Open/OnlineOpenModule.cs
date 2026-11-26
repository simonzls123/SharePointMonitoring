using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Archive.Core.Open
{
    public sealed class OnlineOpenOptions
    {
        /// <summary>本模块接管的站点路径（server-relative，如 /sites/A；"/" 表示整个 Web 应用）。</summary>
        public string[] SitePaths { get; set; } = Array.Empty<string>();
        /// <summary>
        /// 中心不可达时的策略：true=全部放行（可用性优先，旧行为）；
        /// false=**写动词一律 403、读动词仍放行**（安全优先，默认）。
        /// 现场实测（2026-09-19）：模块指向的中心停止服务时，若按"全部放行"处理，
        /// WebDAV 直接读到占位内容且 PUT 能覆盖归档文档——必须至少保证写被拒绝。
        /// </summary>
        public bool FailOpenWhenCenterUnavailable { get; set; } = false;
        /// <summary>解析结果缓存秒数（0=不缓存）。</summary>
        public int ResolveCacheSeconds { get; set; } = 30;
    }

    public sealed class OnlineOpenRequest
    {
        public string Method { get; set; } = "GET";
        /// <summary>server-relative URL（如 /sites/A/Shared Documents/a.docx）。</summary>
        public string Url { get; set; } = string.Empty;
        public string? SiteUrl { get; set; }
        public string? User { get; set; }
        /// <summary>
        /// 是否"人在浏览器里点开"（Accept 含 text/html 且不是 Office/WebDAV 客户端）。
        /// 是 → 跳到归档中心的在线预览页（内嵌 DocPreview）；
        /// 否 → 照旧把归档字节交给客户端（Office 用 Word 打开、WebDAV 双击打开就走这条）。
        /// </summary>
        public bool WantsHtmlPage { get; set; }
    }

    public sealed class OnlineOpenTarget
    {
        public string ArchiveId { get; set; } = string.Empty;
        public string? FileName { get; set; }
        public long Length { get; set; }
        public string? Sha256 { get; set; }
    }

    /// <summary>查询"该 URL 是否已归档"（真实实现调用中心 online-open/resolve）。</summary>
    public interface IOnlineOpenResolver
    {
        Task<OnlineOpenTarget?> ResolveAsync(string? siteUrl, string url, CancellationToken ct = default);
    }

    /// <summary>把决策落到具体响应（真实实现是 HttpModule：写状态码/响应头/代理内容）。</summary>
    public interface IOnlineOpenSink
    {
        /// <summary>拒绝写请求：403 + X-Archive-ReadOnly（target 可能为空：如索引不可用时）。</summary>
        void DenyWrite(OnlineOpenTarget? target, string reason);
        /// <summary>从归档存储返回只读内容（inline，支持 Range）；headOnly=true 时只写头。</summary>
        Task ServeArchivedAsync(OnlineOpenTarget target, bool headOnly, CancellationToken ct = default);
        /// <summary>DAV 能力声明：支持读，不声明 LOCK（Office 因此以只读打开）。</summary>
        void ServeOptions();
        /// <summary>
        /// 对**未认证**的读请求发标准 Windows 质询（401 + WWW-Authenticate: Negotiate/NTLM），
        /// 与 SharePoint 对普通文件的行为一致。
        /// 现场事故（2026-09-21）：WebDAV 重定向器/Office 打开归档文件时先发匿名 HEAD，
        /// 若把中心的 401（JSON body + 自己的头）原样转发，客户端**不会**带凭据重试，
        /// 表现就是"输入账号密码后仍提示无权限 / Word 卡住弹登录框"。
        /// </summary>
        void ChallengeWindowsAuth();
        /// <summary>只读属性（PROPFIND）。</summary>
        void ServeReadOnlyProperties(OnlineOpenTarget target);
        /// <summary>
        /// 把浏览器导航送到 DocPreview 查看器（只读）。
        /// 由实现方在**服务端**用当前用户身份建好会话，再用 302 把浏览器送到查看器 URL——
        /// 这样浏览器不需要再向归档中心做一次 Windows 认证（现场要求：点占位直接看预览，不要再弹账号框）。
        /// </summary>
        Task RedirectToPreviewAsync(OnlineOpenTarget target, CancellationToken ct = default);
    }

    /// <summary>
    /// 只读在线打开的请求处理逻辑（PRD v3 R8）。放在核心库是为了可回归测试：
    /// WFE 上的 HttpModule 只是把 System.Web 的请求/响应适配到 <see cref="IOnlineOpenSink"/>，
    /// 判断逻辑（是否归档、方法是否允许、失败如何降级）全部在这里并被单元测试覆盖。
    ///
    /// 返回 true = 本模块已接管该请求（调用方必须结束管道）；false = 放行给 SharePoint 原管道。
    /// </summary>
    public sealed class OnlineOpenModule
    {
        private readonly IOnlineOpenResolver _resolver;
        private readonly IOnlineOpenSink _sink;
        private readonly OnlineOpenOptions _options;
        private readonly Dictionary<string, (OnlineOpenTarget? Target, DateTime ExpiresUtc)> _cache
            = new Dictionary<string, (OnlineOpenTarget?, DateTime)>(StringComparer.OrdinalIgnoreCase);
        private readonly object _cacheLock = new object();

        public OnlineOpenModule(IOnlineOpenResolver resolver, IOnlineOpenSink sink, OnlineOpenOptions? options = null)
        {
            _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
            _sink = sink ?? throw new ArgumentNullException(nameof(sink));
            _options = options ?? new OnlineOpenOptions();
        }

        /// <summary>可选诊断日志（排查"解析失败导致放行"这类静默问题）。</summary>
        public Action<string>? Log { get; set; }

        /// <summary>该 URL 是否在本模块接管范围内。</summary>
        public bool InScope(string? url)
        {
            var u = (url ?? string.Empty).Replace('\\', '/');
            if (u.Length == 0) return false;
            var paths = _options.SitePaths ?? Array.Empty<string>();
            if (paths.Length == 0) return false;
            foreach (var raw in paths)
            {
                var p = (raw ?? string.Empty).TrimEnd('/');
                if (p.Length == 0 || p == "/") return true;                       // 整个 Web 应用
                if (u.StartsWith(p + "/", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(u, p, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        public async Task<bool> HandleAsync(OnlineOpenRequest request, CancellationToken ct = default)
        {
            if (request == null || !InScope(request.Url)) return false;

            OnlineOpenTarget? target;
            try
            {
                target = await ResolveCachedAsync(request.SiteUrl, request.Url, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // 中心不可达：默认"安全优先"——写动词一律拒绝（任何人都不能改占位/归档内容），
                // 读动词放行（SharePoint 会返回占位内容，是可见的功能降级，不是数据损坏）。
                Log?.Invoke("resolve failed: " + ex.Message);
                if (_options.FailOpenWhenCenterUnavailable) return false;
                if (!ArchiveOpenRouter.IsWriteMethod(request.Method))
                {
                    Log?.Invoke("center unavailable: read method passed through (" + request.Method + ")");
                    return false;
                }
                _sink.DenyWrite(null, "归档索引不可用：" + ex.Message);
                return true;
            }

            var decision = ArchiveOpenRouter.Decide(request.Method, archived: target != null);

            // 未认证（匿名）读请求：直接发标准 Windows 质询，让客户端带凭据重试。
            // 必须在"跳预览/发字节"之前——否则客户端拿到的是中心的 401，不会重试（实测见接口注释）。
            if (target != null && string.IsNullOrWhiteSpace(request.User) &&
                !ArchiveOpenRouter.IsWriteMethod(request.Method))
            {
                Log?.Invoke("anonymous " + request.Method + " → windows auth challenge: " + request.Url);
                _sink.ChallengeWindowsAuth();
                return true;
            }

            // 浏览器点开归档文档 → 不发字节，直接跳到中心的在线预览页（PRD：SP 里点占位 = 在线预览）。
            // Office 桌面端 / WebDAV / 下载器不带 text/html（或 UA 命中 Office/WebDAV），仍然走下面的只读内容服务。
            //
            // 但**未认证的请求不能跳**（现场 2026-09-20：表现为"每次打开 SP 里的归档文档都弹账号框"）：
            // 这里若直接 302，浏览器就拿不到 SharePoint/中心该给的 401 质询，
            // 于是跳到 :5000 页面才被质询一次、用户手输账号后又一次 → 反复弹框。
            // 正确顺序：放行给下面的只读代理 → 中心对匿名请求回 401 + WWW-Authenticate（已透传），
            // 浏览器/Office 自动带 Windows 凭据重试 → 这时 request.User 有值 → 再 302 到查看器，全程不再弹框。
            if (target != null && request.WantsHtmlPage && !string.IsNullOrWhiteSpace(request.User) &&
                string.Equals(request.Method, "GET", StringComparison.OrdinalIgnoreCase))
            {
                Log?.Invoke("browser navigation → redirect to preview page: " + request.Url);
                await _sink.RedirectToPreviewAsync(target, ct).ConfigureAwait(false);
                return true;
            }
            switch (decision.Action)
            {
                case ArchiveOpenAction.PassThrough:
                    return false;
                case ArchiveOpenAction.ServeReadOnly:
                    await _sink.ServeArchivedAsync(target!, headOnly: string.Equals(request.Method, "HEAD", StringComparison.OrdinalIgnoreCase), ct)
                        .ConfigureAwait(false);
                    return true;
                case ArchiveOpenAction.ServeOptions:
                    _sink.ServeOptions();
                    return true;
                case ArchiveOpenAction.ServeReadOnlyProperties:
                    _sink.ServeReadOnlyProperties(target!);
                    return true;
                default:
                    _sink.DenyWrite(target, decision.Reason ?? "归档文档禁止写入");
                    return true;
            }
        }

        private async Task<OnlineOpenTarget?> ResolveCachedAsync(string? siteUrl, string url, CancellationToken ct)
        {
            var key = (siteUrl ?? string.Empty) + "|" + url;
            if (_options.ResolveCacheSeconds > 0)
            {
                lock (_cacheLock)
                {
                    if (_cache.TryGetValue(key, out var hit) && hit.ExpiresUtc > DateTime.UtcNow) return hit.Target;
                }
            }

            var target = await _resolver.ResolveAsync(siteUrl, url, ct).ConfigureAwait(false);
            if (_options.ResolveCacheSeconds > 0)
            {
                lock (_cacheLock) { _cache[key] = (target, DateTime.UtcNow.AddSeconds(_options.ResolveCacheSeconds)); }
            }
            return target;
        }
    }
}
