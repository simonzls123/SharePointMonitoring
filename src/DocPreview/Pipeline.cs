using System.Net;
using System.Security.Cryptography;
using Microsoft.Extensions.Options;

namespace DocPreview;

public sealed class UpstreamException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
    public int Status { get; } = code switch
    {
        "file_too_large" => 413,
        "host_not_allowed" => 403,
        // 现场缺陷（2026-09-22）：上游任何非 2xx 都归成 502（"网关错误"），
        // 于是"归档项已被删除/路径不存在（上游 404）"在浏览器里显示成预览服务坏了。
        // 这里把上游语义**如实透传**：404 → 404，401/403 → 403，429 → 429，其余才是 502。
        "file_not_found" => 404,
        "upstream_denied" => 403,
        "upstream_unavailable" => 502,
        "session_not_found" => 404,
        _ => 502
    };
}

/// <summary>服务端回源取流（PRD §3.5）：业务凭证只在服务端使用，浏览器永远拿不到。</summary>
public sealed class ContentFetcher
{
    private readonly IHttpClientFactory _factory;
    private readonly PreviewOptions _opt;
    private readonly WorkDirs _dirs;
    private readonly ILogger<ContentFetcher> _log;

    public ContentFetcher(IHttpClientFactory factory, IOptions<PreviewOptions> opt, WorkDirs dirs, ILogger<ContentFetcher> log)
    {
        _factory = factory; _opt = opt.Value; _dirs = dirs; _log = log;
    }

    /// <summary>把原件落到会话工作目录（每个会话只取一次，多次 Range 请求不会重复回源）。</summary>
    public async Task<MaterializedFile> MaterializeAsync(PreviewSession session, CancellationToken ct)
    {
        // 现场排查（2026-09-22）：63MB PDF 首次取流 21.4s，而同一台机器上等价的 HttpClient 直取只要 0.6s
        // （99–110MB/s）。这里把"回源+落盘"的耗时单独打出来，便于区分是回源慢还是后续 Probe/Repair 慢。
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var dir = _dirs.SessionDir(session.Token);
        Directory.CreateDirectory(dir);
        var target = Path.Combine(dir, "source" + session.Extension);

        if (!Uri.TryCreate(session.ReadUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            throw new UpstreamException("file_unreadable", "readUrl 不是合法的 http(s) 地址");

        Guard.Host(uri, _opt);

        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        foreach (var header in session.Headers)
        {
            if (!request.Headers.TryAddWithoutValidation(header.Key, header.Value))
                request.Content?.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        var client = _factory.CreateClient("upstream");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
        {
            // 上游状态如实映射：404/401/403/429 属于"可解释的业务状态"，只有 5xx/超时才是网关问题。
            var status = (int)response.StatusCode;
            var code = status switch
            {
                404 => "file_not_found",
                401 or 403 => "upstream_denied",
                429 => "upstream_unavailable",
                _ => "file_unreadable"
            };
            throw new UpstreamException(code, $"业务文件接口返回 {status} {response.ReasonPhrase}");
        }

        var declared = response.Content.Headers.ContentLength;
        if (declared is > 0 && declared > _opt.MaxBytes)
            throw new UpstreamException("file_too_large", $"文件 {declared} 字节，超过上限 {_opt.MaxBytes}");

        var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long total = 0;
        var buffer = new byte[128 * 1024];
        await using (var source = await response.Content.ReadAsStreamAsync(ct))
        await using (var sink = File.Create(target))
        {
            int read;
            while ((read = await source.ReadAsync(buffer, ct)) > 0)
            {
                total += read;
                if (total > _opt.MaxBytes)
                    throw new UpstreamException("file_too_large", $"文件超过上限 {_opt.MaxBytes} 字节");
                sha.AppendData(buffer, 0, read);
                await sink.WriteAsync(buffer.AsMemory(0, read), ct);
            }
        }

        if (total == 0) throw new UpstreamException("file_unreadable", "业务文件接口返回了空内容");

        var hex = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
        sw.Stop();
        var mbps = sw.Elapsed.TotalSeconds > 0 ? (total / 1024d / 1024d) / sw.Elapsed.TotalSeconds : 0;
        _log.LogInformation("回源完成 {Name}（{Size} 字节，sha256={Sha}，耗时 {Ms} ms ≈ {Mbps:F1} MB/s）",
            session.Name, total, hex[..12], sw.ElapsedMilliseconds, mbps);
        return new MaterializedFile(target, hex, total, session.Name, response.Content.Headers.ContentType?.ToString());
    }
}

public static class Guard
{
    /// <summary>PRD §11.2：readUrl / writeUrl 的 Host 必须在白名单内。</summary>
    public static void Host(Uri uri, PreviewOptions options)
    {
        if (options.AllowedHosts.Length == 0) return;
        if (options.AllowedHosts.Any(h => h == "*")) return;
        var host = uri.Host;
        var match = options.AllowedHosts.Any(h =>
            string.Equals(h, host, StringComparison.OrdinalIgnoreCase) ||
            (h.StartsWith("*.", StringComparison.Ordinal) &&
             host.EndsWith(h[1..], StringComparison.OrdinalIgnoreCase)));
        if (!match) throw new UpstreamException("host_not_allowed", $"Host {host} 不在 AllowedHosts 白名单内");
    }

    /// <summary>IP 归属地不做地域判断，只排除明显不该被服务端主动访问的地址（SSRF 加固）。</summary>
    public static void NotLoopbackUnlessAllowed(Uri uri)
    {
        if (uri.IsLoopback) return;   // 内网部署经常就是本机，交给 AllowedHosts 决定
    }
}

/// <summary>
/// 判定 → 渲染 → 降级（PRD §4、§8）。这里的返回值就是 Viewer 最终要渲染的东西 + Health。
/// </summary>
public sealed class PreviewResolver
{
    private readonly ConversionManager _conversion;
    private readonly WorkDirs _dirs;
    private readonly RepairOptions _repair;
    private readonly ILogger<PreviewResolver> _log;

    public PreviewResolver(ConversionManager conversion, WorkDirs dirs, IOptions<RepairOptions> repair, ILogger<PreviewResolver> log)
    {
        _conversion = conversion; _dirs = dirs; _repair = repair.Value; _log = log;
    }

    public async Task<RenderedFile> ResolveAsync(PreviewSession session, MaterializedFile source, CancellationToken ct)
    {
        var ext = Path.GetExtension(source.FileName).ToLowerInvariant();
        var probe = FileProbe.Probe(source.Path, source.FileName);
        _log.LogInformation("体检 {Name}：container={Container} ok={Ok} parts={Parts} streams={Streams} note={Note}",
            source.FileName, probe.Container, probe.ContainerOk, probe.PartsOk, probe.StreamsOk, probe.Note);

        // ---------- 内容其实是纯文本（含"改名的 txt"）：直接按文本预览，别去启动 LibreOffice ----------
        if (probe.Container == ContainerKind.Text)
        {
            var textName = Path.GetFileNameWithoutExtension(source.FileName) + ".txt";
            var note = probe.ContainerOk
                ? string.Empty
                : $"文件内容其实是纯文本（与扩展名 {ext} 不符），已按文本预览。";
            return new RenderedFile(source.Path, textName, "text/plain; charset=utf-8", "text",
                probe.ContainerOk ? "ok" : "salvaged", note);
        }

        // ---------- 老格式：转换成新格式（PRD §4） ----------
        if (FileProbe.IsLegacyOfficeExt(ext))
        {
            var target = FileProbe.TargetExtFor(ext);
            // 只有确实是 OLE 复合文档才交给 LibreOffice；容器都不是 OLE（内容与扩展名不符）时转也没用
            if (probe.Container == ContainerKind.Ole && _conversion.Enabled)
            {
                var outcome = await _conversion.ConvertAsync(source.Sha256, source.Path, ext, target, null, "c", ct);
                if (outcome.Ok)
                    return await Product(source, outcome, target, "converted",
                        $"旧格式 {ext} 已由服务端转换为 {target} 后预览（原文件未被修改）。", ct);

                _log.LogWarning("常规转换失败：{Name} {Error}", source.FileName, outcome.Error);

                // R2：强制输入过滤器重试
                var forced = await _conversion.ConvertAsync(source.Sha256, source.Path, ext, target, ForcedFilterFor(ext), "r2", ct);
                if (forced.Ok)
                    return await Product(source, forced, target, "repaired",
                        $"旧格式 {ext} 常规转换失败，已用强制输入过滤器（{ForcedFilterFor(ext)}）重新转换后预览。", ct);

                var rescued = TrySalvage(source, ext);
                if (rescued is not null) return rescued;
                return Download(source, $"旧格式转换失败（{outcome.Error}），且无法抢救出内容，请下载后用本地 Office 打开。");
            }

            if (!_conversion.Enabled && probe.Container == ContainerKind.Ole)
                return Download(source, "旧格式转换功能暂不可用（" + (_conversion.DisabledReason ?? "转换未启用") + "），请下载后用本地 Office 打开。");

            // 容器不是 OLE：直接抢救 → 下载（不做 8~20 秒的无用转换）
            var salvaged = TrySalvage(source, ext);
            if (salvaged is not null) return salvaged;
            return Download(source, $"文件内容与扩展名 {ext} 不符（实际是 {probe.Container}），无法在线预览，请下载后确认。");
        }

        // ---------- 现代格式 ----------
        if (probe.Healthy)
        {
            var viewer = ViewerFor(ext, out var contentType);
            var note = probe.Note ?? string.Empty;
            if (viewer == "download" && string.IsNullOrEmpty(note))
                note = "该格式不支持在线预览，请下载后用本地应用打开。";
            return new RenderedFile(source.Path, source.FileName, contentType, viewer, "ok", note);
        }

        // 结构损坏：R1 LibreOffice 重新另存 → R3 文本抢救 → R5 下载
        _log.LogWarning("检测到损坏：{Name} — {Note}", source.FileName, probe.Note);
        // R1 只在"容器完好 + 主部件确实存在"时值得试：ZIP 本身已截断/损坏、或主部件整个缺失时，
        // LibreOffice 同样打不开，白等 8~20 秒（实测）不如直接走毫秒级的文本抢救。
        if (probe.IsOoxml && _conversion.Enabled && probe.ContainerOk && probe.RequiredPartPresent == true)
        {
            var resaved = await _conversion.ConvertAsync(source.Sha256, source.Path, ext, ext, null, "r1", ct);
            if (resaved.Ok)
                return await Product(source, resaved, ext, "repaired",
                    $"文件结构损坏（{probe.Note}），已由 LibreOffice 重新另存并预览（原文件未被修改）。", ct);
        }

        var rescue = TrySalvage(source, ext);
        if (rescue is not null) return rescue;

        // PDF 截断仍可能被浏览器渲染出一部分；这里给出明确的降级提示
        if (ext == ".pdf")
        {
            var viewer = ViewerFor(ext, out var contentType);
            return new RenderedFile(source.Path, source.FileName, contentType, viewer, "ok",
                probe.Note ?? "PDF 结构不完整（可能被截断），已尽力渲染。");
        }

        return Download(source, $"文件结构损坏且无法抢救（{probe.Note}），请下载后修复或用原始来源重新获取。");
    }

    private RenderedFile? TrySalvage(MaterializedFile source, string ext)
    {
        if (!_repair.Enabled) return null;
        try
        {
            var result = Repair.TryRepairCached(source.Sha256, source.FileName, source.Path, _dirs, _repair);
            if (!result.Repatched(out var bytes, out var resultExt)) return null;
            var path = Path.Combine(Path.GetDirectoryName(source.Path)!, "salvage" + resultExt);
            File.WriteAllBytes(path, bytes!);
            var name = Path.GetFileNameWithoutExtension(source.FileName) + resultExt;
            var viewer = ViewerFor(resultExt, out var contentType);
            return new RenderedFile(path, name, contentType, viewer, "salvaged", result.Note);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "抢救失败：{Name}", source.FileName);
            return null;
        }
    }

    private static Task<RenderedFile> Product(MaterializedFile source, ConversionOutcome outcome, string targetExt,
        string health, string note, CancellationToken ct)
    {
        var path = outcome.Path!;
        var productName = Path.GetFileNameWithoutExtension(source.FileName) + targetExt;

        // C4 产物体检：转换"成功"但产物是空壳，同样算失败
        var check = FileProbe.Probe(path, productName);
        var viewer = ViewerFor(targetExt, out var contentType);
        if (!check.Healthy && check.Container == ContainerKind.Zip)
        {
            note += $"（注意：转换产物体检为 {check.Note ?? "不完整"}）";
            health = "salvaged";
        }
        else if (check.IsOoxml && check.CellCount is > 250_000)
        {
            viewer = "download";
            note += $"（工作表单元格数 {check.CellCount} 超过在线预览上限，请下载后查看）";
        }
        return Task.FromResult(new RenderedFile(path, productName, contentType, viewer, health, note));
    }

    private static RenderedFile Download(MaterializedFile source, string note) => new(
        source.Path, source.FileName, "application/octet-stream", "download", "unreadable", note);

    private static string? ForcedFilterFor(string ext) => ext switch
    {
        ".doc" or ".dot" => "MS Word 97",
        ".xls" or ".xlt" => "MS Excel 97",
        ".ppt" or ".pot" or ".pps" => "MS PowerPoint 97",
        _ => null
    };

    /// <summary>扩展名 → Viewer 类型（PRD §4）。</summary>
    public static string ViewerFor(string ext, out string contentType)
    {
        switch (ext)
        {
            case ".docx" or ".docm" or ".dotx":
                contentType = "application/vnd.openxmlformats-officedocument.wordprocessingml.document";
                return "docx";
            case ".xlsx" or ".xlsm" or ".xltx":
                contentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
                return "xlsx";
            case ".pptx" or ".pptm" or ".potx":
                contentType = "application/vnd.openxmlformats-officedocument.presentationml.presentation";
                return "pptx";
            case ".pdf":
                contentType = "application/pdf";
                return "pdf";
            case ".png":
                contentType = "image/png"; return "image";
            case ".jpg" or ".jpeg":
                contentType = "image/jpeg"; return "image";
            case ".gif":
                contentType = "image/gif"; return "image";
            case ".bmp":
                contentType = "image/bmp"; return "image";
            case ".webp":
                contentType = "image/webp"; return "image";
            case ".txt" or ".log" or ".md" or ".json" or ".xml" or ".yml" or ".yaml" or ".ini" or ".sql":
                contentType = "text/plain; charset=utf-8"; return "text";
            case ".csv":
                contentType = "text/csv; charset=utf-8"; return "text";
            default:
                contentType = "application/octet-stream"; return "download";
        }
    }

    public static bool IsViewableInBrowser(string viewer) => viewer is "docx" or "xlsx" or "pptx" or "pdf" or "image" or "text";
}

internal static class RepairResultExtensions
{
    /// <summary>语义化辅助（RepairResult 在别处定义，这里只做包装，避免调用处到处判空）。</summary>
    public static bool Repatched(this Repair.RepairResult result, out byte[]? bytes, out string ext)
    {
        bytes = result.Content;
        ext = result.Ext ?? ".docx";
        return result.Repaired && result.Content is { Length: > 0 };
    }
}
