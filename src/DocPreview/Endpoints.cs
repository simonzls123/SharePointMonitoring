using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace DocPreview;

public sealed class CreateSessionRequest
{
    public string? Name { get; set; }
    public string? ReadUrl { get; set; }
    public string? WriteUrl { get; set; }
    public Dictionary<string, string>? Headers { get; set; }
    public string? User { get; set; }
    public string? Mode { get; set; }
    public int? TtlSeconds { get; set; }
}

/// <summary>PRD §10 的 5 个端点 + /health。</summary>
public static class DocPreviewEndpoints
{
    public static void Map(WebApplication app)
    {
        app.MapPost("/api/sessions", CreateSession);
        app.MapMethods("/api/sessions/{token}/content", new[] { "GET", "HEAD" }, GetContent);
        app.MapPut("/api/sessions/{token}/content", PutContent);
        app.MapGet("/s/{token}", (HttpContext ctx, string token, SessionStore store, IWebHostEnvironment env, IOptions<PreviewOptions> opt)
            => Page(ctx, token, store, env, opt, "viewer"));
        app.MapGet("/e/{token}", (HttpContext ctx, string token, SessionStore store, IWebHostEnvironment env, IOptions<PreviewOptions> opt)
            => Page(ctx, token, store, env, opt, "editor"));
        app.MapGet("/health", Health);
        app.MapGet("/", (HttpContext ctx) => Results.Content(HomePage(ctx.Request.PathBase), "text/html; charset=utf-8"));
    }

    // ---------------------------------------------------------------- POST /api/sessions
    private static async Task<IResult> CreateSession(
        HttpContext ctx, CreateSessionRequest body, SessionStore store,
        IOptions<PreviewOptions> opt, AuditLog audit)
    {
        var options = opt.Value;
        var caller = ResolveCaller(ctx, options);
        if (caller is null) return Err(401, "invalid_api_key", "缺少或无效的 X-Api-Key");

        if (string.IsNullOrWhiteSpace(body.Name)) return Err(400, "missing_name", "缺少 name（文件名，Viewer 用它判断类型）");
        if (string.IsNullOrWhiteSpace(body.User)) return Err(400, "missing_user", "缺少 user（业务系统必须带上当前用户，用于审计）");
        if (string.IsNullOrWhiteSpace(body.ReadUrl) || !Uri.TryCreate(body.ReadUrl, UriKind.Absolute, out var readUri))
            return Err(400, "invalid_read_url", "缺少或非法的 readUrl");
        Uri? writeUri = null;
        if (!string.IsNullOrWhiteSpace(body.WriteUrl))
        {
            if (!Uri.TryCreate(body.WriteUrl, UriKind.Absolute, out writeUri))
                return Err(400, "invalid_write_url", "writeUrl 不是合法的绝对地址");
        }

        var mode = string.Equals(body.Mode, "edit", StringComparison.OrdinalIgnoreCase) ? "edit" : "view";
        if (mode == "edit")
        {
            if (!options.EditEnabled) return Err(403, "edit_disabled", "服务端未开启编辑功能（Preview:EditEnabled=false）");
            if (writeUri is null) return Err(400, "write_url_missing", "mode=edit 时必须提供 writeUrl");
        }

        try
        {
            Guard.Host(readUri, options);
            if (writeUri is not null) Guard.Host(writeUri, options);
        }
        catch (UpstreamException ex)
        {
            return Err(ex.Status, ex.Code, ex.Message);
        }

        var session = store.Create(caller, body.User!, body.Name!, body.ReadUrl!, body.WriteUrl, body.Headers, mode, body.TtlSeconds);
        var basePath = BasePath(ctx);

        await audit.WriteAsync(caller, session.User, session.Name, "session", null, "ok", null, ClientIp(ctx), null,
            detail: mode, userAgent: ctx.Request.Headers.UserAgent.ToString());

        return Results.Json(new
        {
            token = session.Token,
            viewerUrl = $"{basePath}/s/{session.Token}",
            editorUrl = mode == "edit" ? $"{basePath}/e/{session.Token}" : null,
            expiresAt = session.ExpiresAt
        });
    }

    // ---------------------------------------------------------------- GET /api/sessions/{token}/content
    private static async Task<IResult> GetContent(
        HttpContext ctx, string token, SessionStore store, ContentFetcher fetcher,
        PreviewResolver resolver, IOptions<PreviewOptions> opt, AuditLog audit, StreamGate gate)
    {
        var stopwatch = Stopwatch.StartNew();
        if (!store.TryGet(token, out var session))
            return Err(404, "session_not_found", "会话不存在或已过期");

        await gate.WaitAsync(ctx.RequestAborted);
        try
        {
            var (source, rendered) = await ResolveAsync(session, fetcher, resolver, ctx.RequestAborted);

            var download = IsDownloadRequest(ctx) || rendered.Viewer == "download";
            ctx.Response.Headers["X-Preview-Health"] = rendered.Health;
            ctx.Response.Headers["X-Preview-Viewer"] = rendered.Viewer;
            ctx.Response.Headers["X-Preview-Name"] = Encode(rendered.FileName);
            if (!string.IsNullOrEmpty(rendered.Note)) ctx.Response.Headers["X-Preview-Note"] = Encode(rendered.Note);
            ctx.Response.Headers["Cache-Control"] = "private, no-store";
            ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";

            await audit.WriteAsync(session.Caller, session.User, session.Name, download ? "download" : "view",
                rendered.Health, "ok", rendered.FileName == session.Name ? source.Size : new FileInfo(rendered.Path).Length,
                ClientIp(ctx), stopwatch.ElapsedMilliseconds, detail: rendered.Viewer,
                userAgent: ctx.Request.Headers.UserAgent.ToString());

            return Results.File(rendered.Path, rendered.ContentType, download ? rendered.FileName : null, enableRangeProcessing: true);
        }
        catch (UpstreamException ex)
        {
            await audit.WriteAsync(session.Caller, session.User, session.Name, "view", null, ex.Code, null,
                ClientIp(ctx), stopwatch.ElapsedMilliseconds, detail: ex.Message);
            return Err(ex.Status, ex.Code, ex.Message);
        }
        catch (Exception ex)
        {
            await audit.WriteAsync(session.Caller, session.User, session.Name, "view", null, "error", null,
                ClientIp(ctx), stopwatch.ElapsedMilliseconds, detail: ex.Message);
            return Err(500, "internal_error", ex.Message);
        }
        finally { gate.Release(); }
    }

    private static async Task<(MaterializedFile Source, RenderedFile Rendered)> ResolveAsync(
        PreviewSession session, ContentFetcher fetcher, PreviewResolver resolver, CancellationToken ct)
    {
        // 同一个会话内串行解析：避免浏览器并发 Range 请求把同一份文件重复回源/重复转换
        await session.ResolveGate.WaitAsync(ct);
        try
        {
            MaterializedFile source;
            if (session.SourceTask is null)
                session.SourceTask = fetcher.MaterializeAsync(session, ct);
            try
            {
                source = await session.SourceTask;
            }
            catch
            {
                session.SourceTask = null;   // 失败的下次请求可以重试
                throw;
            }
            session.SourceSha256 = source.Sha256;
            session.SourceSize = source.Size;

            if (session.Rendered is null)
            {
                var rendered = await resolver.ResolveAsync(session, source, ct);
                // 失败态（unreadable）不缓存：业务侧把内容补上/修好后，用户刷新同一个链接就能恢复，
                // 否则一次失败会把这个会话"粘"死，只能重新去业务系统建会话。
                if (rendered.Health != "unreadable") session.Rendered = rendered;
                else return (source, rendered);
            }
            return (source, session.Rendered);
        }
        finally { session.ResolveGate.Release(); }
    }

    // ---------------------------------------------------------------- PUT /api/sessions/{token}/content
    private static async Task<IResult> PutContent(
        HttpContext ctx, string token, SessionStore store, IOptions<PreviewOptions> opt,
        IHttpClientFactory factory, WorkDirs dirs, AuditLog audit)
    {
        var stopwatch = Stopwatch.StartNew();
        if (!store.TryGet(token, out var session))
            return Err(404, "session_not_found", "会话不存在或已过期");
        if (!session.IsEdit || string.IsNullOrWhiteSpace(session.WriteUrl))
            return Err(400, "write_url_missing", "该会话不是编辑会话，或创建时未提供 writeUrl");

        var options = opt.Value;
        var dir = dirs.SessionDir(token);
        Directory.CreateDirectory(dir);
        var staged = Path.Combine(dir, "writeback" + session.Extension);

        long total = 0;
        var sha = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        var buffer = new byte[128 * 1024];
        await using (var sink = File.Create(staged))
        {
            int read;
            while ((read = await ctx.Request.Body.ReadAsync(buffer, ctx.RequestAborted)) > 0)
            {
                total += read;
                if (total > options.MaxBytes)
                    return Err(413, "file_too_large", $"写回内容超过上限 {options.MaxBytes} 字节");
                sha.AppendData(buffer, 0, read);
                await sink.WriteAsync(buffer.AsMemory(0, read), ctx.RequestAborted);
            }
        }
        if (total == 0) return Err(400, "empty_body", "写回内容为空");
        var newSha = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
        var baseSha = session.SourceSha256;   // 必须在 InvalidateContent 之前取（失效会清掉它）

        try
        {
            var client = factory.CreateClient("upstream");
            using var request = new HttpRequestMessage(HttpMethod.Put, session.WriteUrl);
            request.Content = new ByteArrayContent(await File.ReadAllBytesAsync(staged, ctx.RequestAborted));
            request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(
                string.IsNullOrWhiteSpace(ctx.Request.ContentType) ? "application/octet-stream" : ctx.Request.ContentType!.Split(';')[0]);
            foreach (var header in session.Headers)
            {
                if (!request.Headers.TryAddWithoutValidation(header.Key, header.Value))
                    request.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
            request.Headers.TryAddWithoutValidation("X-End-User", session.User);
            if (!string.IsNullOrEmpty(baseSha))
                request.Headers.TryAddWithoutValidation("X-Base-Sha256", baseSha);   // PRD §9：乐观并发交给业务系统

            using var response = await client.SendAsync(request, ctx.RequestAborted);
            var body = await response.Content.ReadAsStringAsync(ctx.RequestAborted);
            if (!response.IsSuccessStatusCode)
            {
                await audit.WriteAsync(session.Caller, session.User, session.Name, "edit", null, "write_failed",
                    total, ClientIp(ctx), stopwatch.ElapsedMilliseconds, detail: $"{(int)response.StatusCode} {Truncate(body, 300)}");
                return Err(502, "write_failed", $"业务系统写回失败：{(int)response.StatusCode} {Truncate(body, 300)}");
            }

            store.InvalidateContent(token);
            await audit.WriteAsync(session.Caller, session.User, session.Name, "edit", "ok", "ok",
                total, ClientIp(ctx), stopwatch.ElapsedMilliseconds,
                detail: baseSha is null ? $"sha256 (未读取原件) -> {newSha[..12]}" : $"sha256 {baseSha[..12]} -> {newSha[..12]}");

            return Results.Json(new { ok = true, size = total, sha256 = newSha, baseSha256 = baseSha });
        }
        catch (Exception ex)
        {
            await audit.WriteAsync(session.Caller, session.User, session.Name, "edit", null, "write_failed",
                total, ClientIp(ctx), stopwatch.ElapsedMilliseconds, detail: ex.Message);
            return Err(502, "write_failed", ex.Message);
        }
        finally
        {
            try { File.Delete(staged); } catch { }
        }
    }

    // ---------------------------------------------------------------- /s/{token}、/e/{token}
    private static IResult Page(HttpContext ctx, string token, SessionStore store,
        IWebHostEnvironment env, IOptions<PreviewOptions> opt, string page)
    {
        if (!store.TryGet(token, out var session))
            return Results.Content(MessagePage("会话不存在或已过期", "请回到业务系统重新点击预览/编辑。"), "text/html; charset=utf-8", statusCode: 404);
        if (page == "editor" && (!session.IsEdit || !opt.Value.EditEnabled))
            return Results.Content(MessagePage("编辑不可用", "该会话不是编辑会话。"), "text/html; charset=utf-8", statusCode: 403);

        var basePath = BasePath(ctx);
        var bootstrap = JsonSerializer.Serialize(new
        {
            token = session.Token,
            name = session.Name,
            ext = session.Extension,
            mode = session.Mode,
            canEdit = session.IsEdit && session.WriteUrl is not null,
            editEnabled = opt.Value.EditEnabled,
            apiBase = basePath,
            contentUrl = $"{basePath}/api/sessions/{session.Token}/content",
            viewerUrl = $"{basePath}/s/{session.Token}",
            editorUrl = $"{basePath}/e/{session.Token}",
            expiresAt = session.ExpiresAt
        });

        var file = Path.Combine(env.ContentRootPath, "wwwroot", page + ".html");
        var html = File.Exists(file) ? File.ReadAllText(file, Encoding.UTF8) : FallbackPage(page, session.Name);
        html = html.Replace("<!--DOCPREVIEW_BOOTSTRAP-->",
            $"<base href=\"{basePath}/\">" + Environment.NewLine +
            $"<script id=\"docpreview-bootstrap\" type=\"application/json\">{bootstrap}</script>");
        return Results.Content(html, "text/html; charset=utf-8");
    }

    // ---------------------------------------------------------------- /health
    private static IResult Health(ConversionManager conversion, WorkDirs dirs, SessionStore store, IOptions<PreviewOptions> opt)
    {
        var options = opt.Value;
        var cache = conversion.CacheStats();
        return Results.Json(new
        {
            status = "ok",
            version = typeof(DocPreviewEndpoints).Assembly.GetName().Version?.ToString() ?? "3.1",
            conversion = new
            {
                enabled = conversion.Enabled,
                version = conversion.Version,
                reason = conversion.DisabledReason,
                soffice = conversion.SofficePath,
                maxConcurrent = conversion.MaxConcurrent,
                activeJobs = conversion.ActiveJobs,
                inflight = conversion.InflightJobs,
                queueLimit = conversion.QueueLimit,
                cacheFiles = cache.Files,
                cacheMb = Math.Round(cache.Bytes / 1048576.0, 1)
            },
            edit = options.EditEnabled,
            allowedHosts = options.AllowedHosts,
            maxBytes = options.MaxBytes,
            sessions = store.Count,
            auditPath = dirs.TempRoot,
            serverTime = DateTimeOffset.Now
        });
    }

    // ---------------------------------------------------------------- helpers
    private static string? ResolveCaller(HttpContext ctx, PreviewOptions options)
    {
        if (!ctx.Request.Headers.TryGetValue("X-Api-Key", out var provided)) return null;
        var key = provided.ToString();
        if (string.IsNullOrWhiteSpace(key)) return null;
        return options.ApiKeys.TryGetValue(key, out var caller) ? caller : null;
    }

    private static string BasePath(HttpContext ctx) => ctx.Request.PathBase.HasValue ? ctx.Request.PathBase.Value! : string.Empty;

    private static bool IsDownloadRequest(HttpContext ctx) =>
        ctx.Request.Query.TryGetValue("dl", out var dl) && (dl == "1" || dl == "true");

    private static string? ClientIp(HttpContext ctx) => ctx.Connection.RemoteIpAddress?.ToString();

    private static IResult Err(int status, string code, string message) =>
        Results.Json(new { error = code, message }, statusCode: status);

    private static string Truncate(string? s, int max) =>
        string.IsNullOrEmpty(s) ? string.Empty : (s.Length <= max ? s : s[..max]);

    /// <summary>HTTP 头只能是 ISO-8859-1，中文说明用百分号编码传递，前端 decodeURIComponent 还原。</summary>
    private static string Encode(string s) => Uri.EscapeDataString(s.Length > 1500 ? s[..1500] : s);

    private static string HomePage(PathString basePath) => $$"""
        <!doctype html><html lang="zh-CN"><head><meta charset="utf-8">
        <title>DocPreview</title>
        <style>body{font-family:"Microsoft YaHei",Arial,sans-serif;margin:40px;color:#1f2329;background:#f7f8fa}
        .card{max-width:760px;margin:0 auto;background:#fff;border:1px solid #e5e6eb;border-radius:12px;padding:28px 32px;
        box-shadow:0 6px 20px rgba(0,0,0,.05)}code{background:#f2f3f5;padding:2px 6px;border-radius:4px}</style></head>
        <body><div class="card"><h1 style="margin:0 0 8px">DocPreview</h1>
        <p style="color:#606266">独立文档预览与编辑服务（Document Gateway）。业务系统通过 <code>POST {{basePath}}/api/sessions</code>
        创建会话，然后把返回的 <code>viewerUrl</code> 交给浏览器。</p>
        <p style="color:#606266">健康检查：<a href="{{basePath}}/health">{{basePath}}/health</a></p>
        </div></body></html>
        """;

    private static string MessagePage(string title, string message) => $$"""
        <!doctype html><html lang="zh-CN"><head><meta charset="utf-8"><title>{{title}}</title>
        <style>body{font-family:"Microsoft YaHei",Arial,sans-serif;display:flex;align-items:center;justify-content:center;
        height:100vh;margin:0;background:#f7f8fa;color:#1f2329}.box{background:#fff;border:1px solid #e5e6eb;border-radius:12px;
        padding:32px 40px;text-align:center;box-shadow:0 6px 20px rgba(0,0,0,.06)}h1{font-size:20px;margin:0 0 10px}
        p{color:#606266;margin:0}</style></head><body><div class="box"><h1>{{title}}</h1><p>{{message}}</p></div></body></html>
        """;

    /// <summary>前端构建产物缺失时的兜底页（保证服务在没跑 npm build 时也能用）。</summary>
    private static string FallbackPage(string page, string name) => $$"""
        <!doctype html><html lang="zh-CN"><head><meta charset="utf-8"><title>{{name}} · DocPreview</title>
        <style>body{font-family:"Microsoft YaHei",Arial,sans-serif;margin:0;background:#f7f8fa;color:#1f2329}
        header{background:#fff;border-bottom:1px solid #e5e6eb;padding:12px 20px;font-weight:600}
        main{padding:20px}.note{background:#fff;border:1px solid #e5e6eb;border-radius:10px;padding:16px 20px;color:#606266}</style>
        </head><body><header>{{name}}</header><main><div class="note" id="box">正在加载…
        <br>（提示：这是兜底页面，说明 Viewer 前端尚未构建：请运行 tools/Build-DocPreview.ps1）</div></main>
        <script id="docpreview-bootstrap" type="application/json">{}</script>
        </body></html>
        """;
}
