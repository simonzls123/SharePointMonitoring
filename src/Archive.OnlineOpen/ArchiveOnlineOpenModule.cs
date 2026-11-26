using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using Archive.Core.Open;

namespace Archive.OnlineOpen
{
    /// <summary>
    /// WFE 只读代理（PRD v3 R8）。注册方式（web.config）：
    ///   &lt;add name="ArchiveOnlineOpen" type="Archive.OnlineOpen.ArchiveOnlineOpenModule, Archive.OnlineOpen" /&gt;
    /// 行为由 Archive.Core 的 OnlineOpenModule 决策；本类只负责 System.Web 适配与内容代理。
    /// </summary>
    public sealed class ArchiveOnlineOpenModule : IHttpModule
    {
        private static readonly Lazy<OnlineOpenConfig> Config = new Lazy<OnlineOpenConfig>(OnlineOpenConfig.Load);
        private static readonly Lazy<CenterOnlineOpenResolver> Resolver = new Lazy<CenterOnlineOpenResolver>(() => new CenterOnlineOpenResolver(Config.Value));
        private static readonly Lazy<OnlineOpenModule> Module = new Lazy<OnlineOpenModule>(() =>
        {
            var module = new OnlineOpenModule(
                Resolver.Value,
                new HttpSink(Config.Value),
                new OnlineOpenOptions
                {
                    SitePaths = Config.Value.SitePaths,
                    FailOpenWhenCenterUnavailable = Config.Value.FailOpen,
                    ResolveCacheSeconds = Config.Value.CacheSeconds
                });
            module.Log = Diag;
            return module;
        });

        private static readonly HttpClient Content = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };

        /// <summary>未归档文件的中转端点（模块自己应答；预览服务的 readUrl 指向它）。</summary>
        private const string StagePath = "/_layouts/15/SpsArchiveStage.ashx";
        private const string StageKeyHeader = "X-Sps-Stage-Key";

        /// <summary>中转目录的后台清扫定时器（惰性创建，只在真的用到中转时才存在）。</summary>
        private static System.Threading.Timer? _stageTimer;
        private static readonly object StageTimerLock = new object();

        /// <summary>
        /// Discovery XML 里的 proof-key（WOPI 客户端公钥）。生成一次、进程内复用。
        /// 只读预览链路目前不发 proof（我们不做 WOPI 端点，走的是 WopiFrame 拦截 + 归档取流），
        /// 但 SP 解析 discovery 时要求这一段存在且格式正确。
        /// </summary>
        private static readonly Lazy<(string Value, string Modulus, string Exponent)> ProofKey =
            new Lazy<(string, string, string)>(() =>
            {
                try
                {
                    using (var rsa = new System.Security.Cryptography.RSACryptoServiceProvider(2048))
                    {
                        var p = rsa.ExportParameters(false);
                        return (Convert.ToBase64String(rsa.ExportCspBlob(false)),
                                Convert.ToBase64String(p.Modulus ?? Array.Empty<byte>()),
                                Convert.ToBase64String(p.Exponent ?? Array.Empty<byte>()));
                    }
                }
                catch
                {
                    return (string.Empty, string.Empty, string.Empty);
                }
            });

        /// <summary>
        /// 当前请求的 HttpContext。
        /// 现场事故（2026-09-19）：核心库/解析器内部用了 ConfigureAwait(false)，await 之后续体已脱离
        /// ASP.NET 同步上下文，此时 <c>HttpContext.Current</c> 变成 null → 只读代理在写响应时抛
        /// NullReferenceException → 被"模块异常绝不阻断 SharePoint"的兜底吞掉 → **放行**，
        /// 于是 WebDAV/浏览器读到的是占位内容而不是归档内容（写保护不受影响，表现为"读不到、写被拒"）。
        /// AsyncLocal 会随 await 流动，因此这里显式捕获上下文供 sink 使用。
        /// </summary>
        internal static readonly AsyncLocal<HttpContext?> CurrentContext = new AsyncLocal<HttpContext?>();

        /// <summary>
        /// 拦截点必须是 **PostAuthenticateRequest**：现场实测（2026-09-19）在 BeginRequest 阶段
        /// `HttpContext.User` 与 `HttpRequest.LogonUserIdentity` **都是空**（认证还没跑），
        /// 于是中心拿不到身份、一律 401 —— 浏览器/WebDAV 都打不开归档文档。
        /// PostAuthenticateRequest 仍早于处理器执行（WebDAV 的 GET/PROPFIND/PUT 也在此之后才被处理），
        /// 因此既能拿到身份，也能拦住写。
        /// </summary>
        public void Init(HttpApplication context)
        {
            // Discovery XML 必须在**认证之前**就能拿到：New-SPWOPIBinding 是服务端去拉
            // http://<ServerName>/hosting/discovery，站点若开了 Windows 认证会拿到 401，绑定就失败。
            context.BeginRequest += OnBeginRequest;
            context.PostAuthenticateRequest += OnPostAuthenticateRequest;
        }
        public void Dispose() { }

        /// <summary>
        /// 提供 <c>/hosting/discovery</c>（[MS-WOPI] 固定路径），把本服务登记成一个只读 WOPI 查看器。
        /// 这一步是"SP2019 现代页面走 WOPI 打开"的前提；与是否启用 WopiFrame 拦截无关，可独立使用。
        /// </summary>
        private static void OnBeginRequest(object sender, EventArgs e)
        {
            var app = (HttpApplication)sender;
            var ctx = app.Context;
            var path = (ctx.Request.Url?.AbsolutePath ?? string.Empty).TrimEnd('/');
            if (path.EndsWith(StagePath, StringComparison.OrdinalIgnoreCase))
            {
                ServeStagedContent(ctx);
                app.CompleteRequest();
                return;
            }
            if (!path.EndsWith("/hosting/discovery", StringComparison.OrdinalIgnoreCase)) return;
            try
            {
                var k = ProofKey.Value;
                var origin = ctx.Request.Url!.GetLeftPart(UriPartial.Authority);
                var xml = Archive.Core.Open.WopiDiscovery.Build(Config.Value.WopiViewerUrlSrc, "internal-http",
                    k.Value, k.Modulus, k.Exponent, favIconUrl: origin + "/_layouts/15/images/favicon.ico");
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "text/xml; charset=utf-8";
                ctx.Response.TrySkipIisCustomErrors = true;
                ctx.Response.Write(xml);
                Diag("served /hosting/discovery (urlsrc=" + Config.Value.WopiViewerUrlSrc + ")");
            }
            catch (Exception ex) { Diag("discovery failed: " + ex.Message); }
            app.CompleteRequest();
        }

        /// <summary>
        /// 把"未归档文件的中转副本"交给预览服务（它按 readUrl 自己来拉）。
        /// 必须放在 BeginRequest 并且**不依赖 Windows 认证**：拉流的是服务，不是用户浏览器。
        /// 安全性靠两层：32 字节随机令牌 + 只有本模块发给预览服务的取件口令（请求头）。
        /// </summary>
        private static void ServeStagedContent(HttpContext ctx)
        {
            try
            {
                var token = ctx.Request.QueryString["t"];
                var key = ctx.Request.Headers[StageKeyHeader];
                if (string.IsNullOrWhiteSpace(token) || !string.Equals(key, Config.Value.StageKey, StringComparison.Ordinal))
                {
                    Diag("stage: rejected (bad token or key)");
                    ctx.Response.StatusCode = 403;
                    ctx.Response.TrySkipIisCustomErrors = true;
                    return;
                }
                if (token!.IndexOfAny(new[] { '/', '\\', '.', ':' }) >= 0)
                {
                    ctx.Response.StatusCode = 400;
                    return;
                }
                var file = Path.Combine(Config.Value.StageDir, token + ".bin");
                if (!File.Exists(file))
                {
                    Diag("stage: not found " + token);
                    ctx.Response.StatusCode = 404;
                    ctx.Response.TrySkipIisCustomErrors = true;
                    return;
                }
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "application/octet-stream";
                ctx.Response.TrySkipIisCustomErrors = true;
                var info = new FileInfo(file);
                ctx.Response.Headers["Content-Length"] = info.Length.ToString();
                var delivered = false;
                using (var fs = File.OpenRead(file))
                {
                    fs.CopyTo(ctx.Response.OutputStream, 128 * 1024);
                    ctx.Response.OutputStream.Flush();
                    delivered = true;
                }
                // 取件后立即删：预览服务每个会话只拉一次（它会把整份文件物化到自己的会话工作目录），
                // 所以流发完这份中转副本就没用了。之前是"只在下一次写入时顺手扫"，导致最后一批文件长期占盘（实测现场）。
                if (delivered)
                {
                    try { File.Delete(file); } catch (Exception ex) { Diag("stage: 删除失败 " + token + " " + ex.Message); }
                }
                Diag($"stage: served {token} ({info.Length} bytes) 已删除={delivered}");
            }
            catch (Exception ex) { Diag("stage: failed " + ex.Message); }
        }

        private static void OnPostAuthenticateRequest(object sender, EventArgs e)
        {
            var app = (HttpApplication)sender;
            var ctx = app.Context;
            CurrentContext.Value = ctx;
            var url = ctx.Request.Url?.AbsolutePath ?? string.Empty;
            var inScope = Module.Value.InScope(url);
            // 诊断价值：把模块看到的身份一并记下来（现场排查"A16 打开返回 401"时靠这行定位到 BeginRequest 阶段取不到用户）
            Diag($"begin method={ctx.Request.HttpMethod} url={url} inScope={inScope} ctxUser={ctx.User?.Identity?.Name ?? "-"} logonUser={SafeLogonUser(ctx) ?? "-"}");
            if (!inScope) return;

            var request = new OnlineOpenRequest
            {
                Method = ctx.Request.HttpMethod,
                Url = url,
                SiteUrl = ctx.Request.Url?.GetLeftPart(UriPartial.Authority),
                // BeginRequest 阶段 HttpContext.User 还没被认证模块填充（现场实测恒为空 → 中心一律 401），
                // 因此退回 IIS 级身份；匿名（IUSR）视为未认证。
                User = OnlineOpenIdentity.Resolve(ctx.User?.Identity?.Name, SafeLogonUser(ctx)),
                WantsHtmlPage = WantsBrowserPage(ctx)
            };

            bool handled;
            try { handled = Module.Value.HandleAsync(request, CancellationToken.None).GetAwaiter().GetResult(); }
            catch (Exception ex)
            {
                // 模块自身异常绝不阻断 SharePoint（可用性优先）
                HttpContext.Current?.Trace.Warn("ArchiveOnlineOpen", "处理异常，放行请求", ex);
                // 记录类型 + 栈顶：现场排查时这一行直接指到根因（NRE 在 ConfigureAwait 之后的续体里）
                var top = (ex.StackTrace ?? string.Empty).Split('\n').FirstOrDefault()?.Trim();
                Diag("exception: " + ex.GetType().Name + ": " + ex.Message + " | " + top);
                return;
            }
            Diag($"handled={handled} user={request.User ?? "anonymous"} site={request.SiteUrl}");
            // 显式"用我们的预览"标记（库里"归档预览"列就是 <文件URL>?spspreview=1）：
            // 归档文件上面已经跳走了；这里处理**未归档**文件——以当前用户身份把文件读出来交给预览服务。
            if (!handled && request.WantsHtmlPage && IsPreviewMarked(ctx))
            {
                try { handled = ServeSpFilePreview(ctx, url, request.User); }
                catch (Exception ex) { Diag("sp-file preview exception: " + ex.Message); handled = false; }
            }
            if (handled) app.CompleteRequest();
        }

        /// <summary>URL 上是否带显式预览标记（默认 ?spspreview=1）。</summary>
        private static bool IsPreviewMarked(HttpContext ctx)
        {
            try
            {
                var v = ctx.Request.QueryString[Config.Value.PreviewMarker];
                return !string.IsNullOrEmpty(v) && v != "0" && !string.Equals(v, "false", StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        /// <summary>IIS 级登录身份（BeginRequest 阶段即可用；取不到时返回 null）。</summary>
        private static string? SafeLogonUser(HttpContext ctx)
        {
            try { return ctx.Request?.LogonUserIdentity?.Name; }
            catch { return null; }
        }

        /// <summary>
        /// 未归档文件 → 我们的预览：以**当前用户身份**用 SP 对象模型把文件读出来（权限由 SP 自己判），
        /// 落到本地中转目录，然后把一个带令牌的 readUrl 交给预览服务（它是拉流模型），最后 302 到查看器。
        /// </summary>
#if SHAREPOINT_SOM
        private static bool ServeSpFilePreview(HttpContext ctx, string serverRelativeUrl, string? user)
        {
            var cfg = Config.Value;
            if (string.IsNullOrWhiteSpace(cfg.DocPreviewApiKey))
            {
                Diag("sp-file: 未配置 ArchiveOnlineOpen:DocPreviewApiKey，无法建会话");
                return false;
            }

            byte[] bytes;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            string how;
            try
            {
                bytes = ReadSpFile(ctx, serverRelativeUrl, out how) ?? Array.Empty<byte>();
                if (bytes.Length == 0) { Diag("sp-file: 读不到文件 " + serverRelativeUrl); return false; }
            }
            catch (Exception ex)
            {
                Diag("sp-file: 读取失败 " + ex.GetType().Name + ": " + ex.Message);
                return false;
            }
            sw.Stop();

            var rnd = new byte[32];
            using (var rng = System.Security.Cryptography.RandomNumberGenerator.Create()) rng.GetBytes(rnd);
            var token = Convert.ToBase64String(rnd).Replace('+', '-').Replace('/', '_').TrimEnd('=');
            try
            {
                Directory.CreateDirectory(cfg.StageDir);
                File.WriteAllBytes(Path.Combine(cfg.StageDir, token + ".bin"), bytes);
                SweepStage(cfg);
                EnsureStageTimer(cfg);
            }
            catch (Exception ex) { Diag("sp-file: 暂存失败 " + ex.Message); return false; }

            var name = Path.GetFileName(serverRelativeUrl);
            var readUrl = ctx.Request.Url!.GetLeftPart(UriPartial.Authority) + StagePath + "?t=" + token;
            var payload = new Dictionary<string, object?>
            {
                ["name"] = name,
                ["readUrl"] = readUrl,
                ["user"] = user ?? "anonymous",
                ["mode"] = "view",
                ["ttlSeconds"] = 1800,
                ["headers"] = new Dictionary<string, string> { [StageKeyHeader] = cfg.StageKey }
            };
            string? viewerUrl = null;
            var err = "";
            try
            {
                using (var req = new HttpRequestMessage(HttpMethod.Post, cfg.DocPreviewBaseUrl + "/api/sessions"))
                {
                    req.Headers.Add("X-Api-Key", cfg.DocPreviewApiKey);
                    req.Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(payload),
                        Encoding.UTF8, "application/json");
                    using (var resp = Content.SendAsync(req).GetAwaiter().GetResult())
                    {
                        var body = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                        if (resp.IsSuccessStatusCode)
                        {
                            viewerUrl = ExtractPreferredViewerUrl(body);
                        }
                        else { err = (int)resp.StatusCode + " " + body; }
                    }
                }
            }
            catch (Exception ex) { err = ex.Message; }
            if (viewerUrl == null) { Diag("sp-file: 建会话失败 " + err); return false; }

            // 预览服务返回的可能是相对地址（/s/xxx）——必须补成绝对地址，否则浏览器会把它当成 SP 站点下的路径。
            if (!viewerUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            {
                viewerUrl = cfg.DocPreviewBaseUrl.TrimEnd('/') + "/" + viewerUrl.TrimStart('/');
            }

            ctx.Response.StatusCode = 302;
            ctx.Response.RedirectLocation = viewerUrl;
            ctx.Response.Headers["X-Archive-OnlinePreview"] = "spfile";
            ctx.Response.TrySkipIisCustomErrors = true;
            Diag($"sp-file: {serverRelativeUrl} → {viewerUrl}（站点={how}，读 {bytes.Length} 字节 {sw.ElapsedMilliseconds}ms）");
            return true;
        }

        /// <summary>
        /// 用 SP 对象模型按**当前用户身份**读文件内容。
        /// 关键点：站点地址不一定等于请求里的主机（IP 常不在 AAM 里），所以要按
        /// 「请求主机 + 配置的 AAM 主机」× 「/段0/段1、/段0、根」逐个候选去试。
        /// </summary>
        private static byte[]? ReadSpFile(HttpContext ctx, string serverRelativeUrl, out string how)
        {
            how = "";
            var hosts = new List<string> { ctx.Request.Url!.GetLeftPart(UriPartial.Authority) };
            if (!string.IsNullOrWhiteSpace(Config.Value.SomHost) &&
                !hosts.Contains(Config.Value.SomHost!, StringComparer.OrdinalIgnoreCase))
            {
                hosts.Add(Config.Value.SomHost!);
            }
            var seg = serverRelativeUrl.Trim('/').Split('/');
            foreach (var host in hosts)
            {
                var candidates = new List<string>();
                if (seg.Length >= 2) candidates.Add(host + "/" + seg[0] + "/" + seg[1]);
                if (seg.Length >= 1) candidates.Add(host + "/" + seg[0]);
                candidates.Add(host);
                foreach (var cand in candidates)
                {
                    Microsoft.SharePoint.SPSite? site = null;
                    Microsoft.SharePoint.SPWeb? web = null;
                    try
                    {
                        site = new Microsoft.SharePoint.SPSite(cand);
                        web = site.OpenWeb();
                        var f = web.GetFile(serverRelativeUrl);
                        if (!f.Exists) continue;
                        using (var src = f.OpenBinaryStream())
                        using (var ms = new MemoryStream())
                        {
                            src.CopyTo(ms);
                            how = cand;
                            return ms.ToArray();
                        }
                    }
                    catch (Exception ex)
                    {
                        Diag("sp-file: 候选站点 " + cand + " 失败：" + ex.GetType().Name);
                    }
                    finally
                    {
                        try { web?.Dispose(); } catch { }
                        try { site?.Dispose(); } catch { }
                    }
                }
            }
            return null;
        }
#else
        private static bool ServeSpFilePreview(HttpContext ctx, string serverRelativeUrl, string? user)
        {
            Diag("sp-file: 本模块编译时未启用 SOM（用 -p:EnableSharePointSom=true 重新编译），无法预览未归档文件");
            return false;
        }
#endif

        /// <summary>清理过期中转文件（只在写入时顺手扫一遍，避免独立定时器）。</summary>
        private static void SweepStage(OnlineOpenConfig cfg)
        {
            try
            {
                var dir = new DirectoryInfo(cfg.StageDir);
                var deadline = DateTime.UtcNow.AddSeconds(-Math.Max(60, cfg.StageTtlSeconds));
                var files = dir.GetFiles("*.bin");
                var removed = 0;
                long bytes = 0;
                foreach (var f in files)
                {
                    if (f.LastWriteTimeUtc < deadline) { try { f.Delete(); removed++; } catch { } }
                }
                // 容量封顶：仍超上限就从最旧的开始删（大文件连点也不会把 WFE 撑爆）
                var maxBytes = Math.Max(1, cfg.StageMaxMb) * 1024L * 1024L;
                var left = dir.GetFiles("*.bin").OrderBy(f => f.LastWriteTimeUtc).ToList();
                foreach (var f in left) bytes += f.Length;
                foreach (var f in left)
                {
                    if (bytes <= maxBytes) break;
                    try { bytes -= f.Length; f.Delete(); removed++; } catch { }
                }
                if (removed > 0) Diag($"stage: sweep 删除 {removed} 个，当前 {dir.GetFiles("*.bin").Length} 个");
            }
            catch { }
        }

        /// <summary>惰性启动后台清扫（间隔 StageSweepSeconds）。</summary>
        private static void EnsureStageTimer(OnlineOpenConfig cfg)
        {
            if (_stageTimer != null) return;
            lock (StageTimerLock)
            {
                if (_stageTimer != null) return;
                var period = TimeSpan.FromSeconds(Math.Max(60, cfg.StageSweepSeconds));
                _stageTimer = new System.Threading.Timer(_ => { try { SweepStage(cfg); } catch { } },
                    null, period, period);
                Diag($"stage: 后台清扫已启动（间隔 {period.TotalSeconds}s, TTL {cfg.StageTtlSeconds}s, 上限 {cfg.StageMaxMb}MB）");
            }
        }

        /// <summary>
        /// 判断是不是"人在浏览器里点开"：Accept 带 text/html，且 User-Agent 不是 Office/WebDAV。
        /// 前者 → 跳到中心的在线预览页；后者（Word 打开 / WebDAV 双击）要的是**字节**，不能跳转。
        /// </summary>
        private static bool WantsBrowserPage(HttpContext ctx)
        {
            try
            {
                var accept = ctx.Request.Headers["Accept"] ?? string.Empty;
                var ua = ctx.Request.UserAgent ?? string.Empty;
                if (accept.IndexOf("text/html", StringComparison.OrdinalIgnoreCase) < 0) return false;
                foreach (var marker in new[] { "Microsoft Office", "MSOffice", "WebDAV", "ms-word", "ms-excel", "ms-powerpoint" })
                    if (ua.IndexOf(marker, StringComparison.OrdinalIgnoreCase) >= 0) return false;
                return true;
            }
            catch { return false; }
        }

        /// <summary>模块自检日志（默认写在 ProgramData；写失败静默，绝不影响请求）。</summary>
        private static void Diag(string message)
        {
            try
            {
                var dir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "ArchiveOnlineOpen");
                System.IO.Directory.CreateDirectory(dir);
                System.IO.File.AppendAllText(System.IO.Path.Combine(dir, "module.log"),
                    $"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}");
            }
            catch { }
        }

        private static string? ExtractPreferredViewerUrl(string body)
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(body);
                foreach (var name in new[] { "fastViewerUrl", "viewerUrl" })
                {
                    if (doc.RootElement.TryGetProperty(name, out var value)
                        && value.ValueKind == System.Text.Json.JsonValueKind.String)
                        return value.GetString();
                }
            }
            catch (System.Text.Json.JsonException)
            {
                // The caller falls back to the archive byte proxy.
            }
            return null;
        }

        /// <summary>把核心库的决策落到 HttpResponse。</summary>
        private sealed class HttpSink : IOnlineOpenSink
        {
            private readonly OnlineOpenConfig _config;
            public HttpSink(OnlineOpenConfig config) => _config = config;

            /// <summary>取当前请求上下文：优先用模块显式捕获的（跨 await 仍有效），退回 HttpContext.Current。</summary>
            private static HttpContext Ctx => CurrentContext.Value ?? HttpContext.Current!;

            public void DenyWrite(OnlineOpenTarget? target, string reason)
            {
                var ctx = Ctx;
                ctx.Response.StatusCode = 403;
                ctx.Response.Headers["X-Archive-ReadOnly"] = "1";
                ctx.Response.TrySkipIisCustomErrors = true;
                ctx.Response.ContentType = "text/plain; charset=utf-8";
                ctx.Response.Write("该文档已归档，只读打开；如需编辑请先还原。原因：" + reason);
                ReportDenied(Ctx, target?.ArchiveId, reason);
            }

            public async Task ServeArchivedAsync(OnlineOpenTarget target, bool headOnly, CancellationToken ct = default)
            {
                var ctx = Ctx;
                var request = new HttpRequestMessage(HttpMethod.Get,
                    _config.CenterBaseUrl + "/api/archive/open/" + Uri.EscapeDataString(target.ArchiveId) + "/" +
                    Uri.EscapeDataString(string.IsNullOrWhiteSpace(target.FileName) ? target.ArchiveId : target.FileName!));
                var user = OnlineOpenIdentity.Resolve(ctx.User?.Identity?.Name, SafeLogonUser(ctx));
                if (!string.IsNullOrWhiteSpace(user)) request.Headers.Add("X-User", user!);
                var range = ctx.Request.Headers["Range"];
                if (!string.IsNullOrWhiteSpace(range)) request.Headers.TryAddWithoutValidation("Range", range);

                using (var resp = await Content.SendAsync(request, headOnly ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false))
                {
                    ctx.Response.StatusCode = (int)resp.StatusCode;
                    ctx.Response.Headers["X-Archive-ReadOnly"] = "1";
                    ctx.Response.Headers["Accept-Ranges"] = "bytes";
                    if (resp.Content.Headers.ContentType != null) ctx.Response.ContentType = resp.Content.Headers.ContentType.ToString();
                    if (resp.Content.Headers.ContentLength.HasValue) ctx.Response.Headers["Content-Length"] = resp.Content.Headers.ContentLength.Value.ToString();
                    var disposition = resp.Content.Headers.ContentDisposition?.ToString();
                    if (!string.IsNullOrWhiteSpace(disposition)) ctx.Response.Headers["Content-Disposition"] = disposition;
                    if (resp.StatusCode == HttpStatusCode.PartialContent)
                        ctx.Response.Headers["Content-Range"] = resp.Content.Headers.ContentRange?.ToString();

                    // 匿名请求归档文档时中心会返回 401 质询：必须把 WWW-Authenticate 透传给客户端，
                    // 否则浏览器/Office 无法带 Windows 凭据重试（实测：不透传时只能看到 401，拿不到内容）。
                    if (resp.StatusCode == HttpStatusCode.Unauthorized && resp.Headers.WwwAuthenticate.Count > 0)
                    {
                        ctx.Response.Headers["WWW-Authenticate"] =
                            string.Join(", ", resp.Headers.WwwAuthenticate.Select(h => h.ToString()));
                        ctx.Response.TrySkipIisCustomErrors = true;
                    }

                    if (!headOnly)
                    {
                        using (var stream = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false))
                            await stream.CopyToAsync(ctx.Response.OutputStream, 1024 * 1024, ct).ConfigureAwait(false);
                    }
                }
                ctx.Response.TrySkipIisCustomErrors = true;
            }

            public void ServeOptions()
            {
                var ctx = Ctx;
                ctx.Response.StatusCode = 200;
                ctx.Response.Headers["DAV"] = "1,2";                 // 声明 DAV，但**不含 LOCK**（Office 因此只读打开）
                ctx.Response.Headers["MS-Author-Via"] = "DAV";
                ctx.Response.Headers["X-Archive-ReadOnly"] = "1";
                ctx.Response.Headers["Allow"] = "GET, HEAD, OPTIONS, PROPFIND";
            }

            /// <summary>
            /// 匿名读请求 → 发 SharePoint 同款 Windows 质询（401 + Negotiate/NTLM，空 body）。
            /// 现场实测（2026-09-21）：WebDAV 重定向器/Word 打开归档文件时先发匿名 HEAD；
            /// 若不在这里质询，而是把中心的 401 透传，客户端不会带凭据重试 —— Word 直接卡在登录框、
            /// Explorer 报"无权限"。质询本身不带任何内容，符合 RFC 对 401 的要求。
            /// </summary>
            public void ChallengeWindowsAuth()
            {
                var ctx = Ctx;
                ctx.Response.SuppressContent = true;
                ctx.Response.TrySkipIisCustomErrors = true;   // 否则 IIS 会用自定义错误页替换 401 响应
                ctx.Response.StatusCode = 401;
                // 必须与 SharePoint 对普通文件的质询**逐字一致：只发 NTLM**。
                // 对照实验（2026-09-21，同站点同目录）：
                //   SharePoint 普通文件 401 → WWW-Authenticate: NTLM         → Word/资源管理器正常打开
                //   本模块（含 Negotiate）  → WWW-Authenticate: Negotiate,NTLM → 客户端不重试，弹登录框/报无权限
                // Office 的 WebDAV 栈在协商阶段不会对 Negotiate 回落 NTLM，所以多写一个值就废了整条链路。
                ctx.Response.Headers.Add("WWW-Authenticate", "NTLM");
                Diag("windows-auth-challenge(NTLM): " + ctx.Request.Url?.AbsolutePath);
            }

            public void ServeReadOnlyProperties(OnlineOpenTarget target)
            {
                var ctx = Ctx;
                ctx.Response.StatusCode = 207;
                ctx.Response.ContentType = "application/xml; charset=utf-8";
                ctx.Response.Headers["X-Archive-ReadOnly"] = "1";
                var name = HttpUtility.HtmlEncode(target.FileName ?? target.ArchiveId);
                var xml = new StringBuilder()
                    .Append("<?xml version=\"1.0\" encoding=\"utf-8\"?>")
                    .Append("<D:multistatus xmlns:D=\"DAV:\"><D:response><D:propstat><D:prop>")
                    .Append("<D:displayname>").Append(name).Append("</D:displayname>")
                    .Append("<D:getcontentlength>").Append(target.Length).Append("</D:getcontentlength>")
                    .Append("<D:resourcetype/>")
                    .Append("<D:lockdiscovery/><D:supportedlock/>")   // 空 = 不支持锁 → 只读
                    .Append("</D:prop><D:status>HTTP/1.1 200 OK</D:status></D:propstat></D:response></D:multistatus>")
                    .ToString();
                ctx.Response.Write(xml);
            }

            /// <summary>
            /// 浏览器点开归档文档 → 302 跳到归档中心的"在线打开页"（该页内嵌 DocPreview 查看器/编辑器）。
            /// 这一步是现场明确要求：SP 里点占位应该是**在线预览页**，而不是唤起本机 Office 或直接下载；
            /// Office 桌面端与 WebDAV 客户端走的是 ServeArchivedAsync（字节），不经过这里。
            /// </summary>
            public async Task RedirectToPreviewAsync(OnlineOpenTarget target, CancellationToken ct = default)
            {
                var ctx = Ctx;
                var name = string.IsNullOrWhiteSpace(target.FileName) ? target.ArchiveId : target.FileName!;

                // 关键：会话由**服务端**建（带当前用户身份），浏览器只拿到带 token 的查看器 URL。
                // 这样点占位不会再弹一次归档中心的账号框；即使中心开了 Windows 认证也不影响浏览器。
                string? viewerUrl = null;
                try
                {
                    var api = _config.CenterBaseUrl.TrimEnd('/') + "/api/archive/" + Uri.EscapeDataString(target.ArchiveId) + "/docpreview?mode=view";
                    using (var req = new HttpRequestMessage(HttpMethod.Post, api))
                    {
                        var user = OnlineOpenIdentity.Resolve(ctx.User?.Identity?.Name, SafeLogonUser(ctx));
                        if (!string.IsNullOrWhiteSpace(user)) req.Headers.Add("X-User", user!);
                        req.Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json");
                        using (var resp = await Content.SendAsync(req, ct).ConfigureAwait(false))
                        {
                            var body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                            if (resp.IsSuccessStatusCode)
                            {
                                viewerUrl = ExtractPreferredViewerUrl(body);
                            }
                            else { Diag("docpreview api " + (int)resp.StatusCode + ": " + body); }
                        }
                    }
                }
                catch (Exception ex) { Diag("docpreview api exception: " + ex.Message); }

                if (viewerUrl == null)
                {
                    // 预览服务不可用（或建会话失败）时的降级：
                    // 原来跳到中心的 /api/archive/open —— 那条路径对浏览器要**再走一次 Windows 身份质询**
                    // （现场演练实测：预览服务停掉后，浏览器点占位 → 302 → 中心 → **401**，用户看到登录框），
                    // 而且即便过了认证，页面里的查看器还是要连预览服务，照样渲染不出来。
                    // 现在直接走本模块已有的**只读字节代理**（Range/Content-Type/只读标头都齐），
                    // 用户至少能立刻拿到归档文件；预览恢复后自动回到查看器路径。
                    Diag("preview session unavailable -> fallback to read-only byte proxy: " + target.ArchiveId);
                    try
                    {
                        await ServeArchivedAsync(target, headOnly: false, ct).ConfigureAwait(false);
                        return;
                    }
                    catch (Exception ex)
                    {
                        Diag("byte-proxy fallback failed: " + ex.Message);
                    }
                }

                // 还有一条兜底（字节代理也失败，例如中心不可达）：送回中心的在线打开页
                var url = viewerUrl
                    ?? (_config.CenterBaseUrl.TrimEnd('/') + "/api/archive/open/"
                        + Uri.EscapeDataString(target.ArchiveId) + "/" + Uri.EscapeDataString(name));
                ctx.Response.StatusCode = 302;
                ctx.Response.RedirectLocation = url;
                ctx.Response.Headers["X-Archive-OnlinePreview"] = viewerUrl == null ? "page" : "viewer";
                ctx.Response.TrySkipIisCustomErrors = true;
                Diag("redirect-to-preview: " + url);
                // 这里**不能**用 Response.End()：本方法是在 Core 的 async 管道里被 await 调用的
                // （Core 内部全程 ConfigureAwait(false)），续体跑在线程池线程上，
                // Response.End() 抛的 ThreadAbortException 打不到请求线程，只会被
                // "模块异常绝不阻断 SharePoint" 的兜底 catch 吞掉 → 管道继续跑 → 状态码被文件处理器改回 200
                // 并把真实字节吐出来（现场实测：浏览器点占位拿到 200 + docx 字节，Location 头被忽略，等于没跳）。
                // 正确做法与字节代理路径一致：只设状态码/响应头，由 OnPostAuthenticateRequest 里的
                // app.CompleteRequest() 短路管道（它不抛异常、任何事件里都能调用）。
            }

            /// <summary>把"写被拒绝"上报中心审计（尽力而为，不影响响应）。</summary>
            private static void ReportDenied(HttpContext ctx, string? archiveId, string reason)
            {
                try
                {
                    if (string.IsNullOrWhiteSpace(archiveId)) return;   // 没有 archiveId 时不产生无主审计
                    var url = ctx.Request.Url?.AbsolutePath ?? string.Empty;
                    var actor = OnlineOpenIdentity.Resolve(ctx.User?.Identity?.Name, SafeLogonUser(ctx)) ?? "anonymous";
                    var body = "{\"archiveId\":\"" + archiveId!.Replace("\"", "") + "\",\"method\":\"" +
                               ctx.Request.HttpMethod + "\",\"url\":\"" + url.Replace("\\", "/").Replace("\"", "") + "\",\"actor\":\"" +
                               actor.Replace("\\", "\\\\").Replace("\"", "") + "\"}";
                    // 复用同一个 HttpClient；失败静默（审计尽力而为）
                    _ = Content.PostAsync(Config.Value.CenterBaseUrl + "/api/archive/agent/online-open/denied",
                        new StringContent(body, Encoding.UTF8, "application/json"));
                    ctx.Trace.Warn("ArchiveOnlineOpen", "已拒绝写请求：" + reason);
                }
                catch { }
            }
        }
    }
}
