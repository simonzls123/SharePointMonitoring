using System.Diagnostics;

namespace Monitoring.Api.Services;

/// <summary>
/// 归档 Office 文件 → PDF 预览缓存（2026-09-20，"只读预览 + 大文件快 + 稳"）。
///
/// 设计（对应现场选型结论）：
///  · **只读**：只做 Office → PDF 的转换，不做任何编辑/回写；
///  · **快**：结果按内容 SHA256 缓存（内容寻址，天然幂等、不需要失效）；
///    首次转换后的任何一次打开都是"直接流式返回 PDF"，大文件也能秒开；
///    大 PDF 走 HTTP Range（浏览器只取需要的字节）；
///  · **稳**：并发闸门（默认 2）、单次超时（默认 120s）、超时杀进程树、
///    每次转换独立的 LibreOffice 用户配置目录（`-env:UserInstallation`，避免单实例锁互相打架）、
///    临时目录用完即删、失败**绝不**影响归档本体（转换失败只是"这次没得预览"，可下载）；
///  · **可降级**：未安装 LibreOffice（`Archive:PreviewConverter:Enabled=false` 或找不到 soffice）
///    时返回 null → 调用方降级为"前端兜底渲染 / 直接下载"。
/// </summary>
public sealed class ArchivePreviewConverter
{
    private readonly ILogger<ArchivePreviewConverter> _log;
    private readonly SemaphoreSlim _gate;
    private readonly string _sofficePath;
    private readonly string _cacheRoot;
    private readonly TimeSpan _timeout;

    public bool Enabled { get; }
    public string CacheRoot => _cacheRoot;

    public ArchivePreviewConverter(IConfiguration cfg, ILogger<ArchivePreviewConverter> log)
    {
        _log = log;
        var section = cfg.GetSection("Archive:PreviewConverter");
        Enabled = section.GetValue("Enabled", false);
        _sofficePath = section.GetValue<string>("SofficePath") ?? string.Empty;
        var root = section.GetValue<string>("CacheRoot");
        if (string.IsNullOrWhiteSpace(root))
        {
            var storage = cfg.GetValue<string>("Archive:StorageRoot") ?? Path.GetTempPath();
            root = Path.Combine(Path.GetDirectoryName(storage.TrimEnd('/', '\\')) ?? Path.GetTempPath(), "PreviewCache");
        }
        _cacheRoot = root!;
        var maxConcurrent = Math.Max(1, section.GetValue("MaxConcurrent", 2));
        _timeout = TimeSpan.FromSeconds(Math.Max(15, section.GetValue("TimeoutSeconds", 120)));
        _gate = new SemaphoreSlim(maxConcurrent, maxConcurrent);
        if (Enabled && !CanConvert()) Enabled = false;
    }

    /// <summary>配置是否齐全（找得到 soffice.exe）。</summary>
    public bool CanConvert()
        => !string.IsNullOrWhiteSpace(_sofficePath) && File.Exists(_sofficePath);

    /// <summary>转换结果缓存路径（按内容 SHA256；不存在则返回 null）。</summary>
    public string? TryGetCached(string sha256)
    {
        if (string.IsNullOrWhiteSpace(sha256) || sha256.Length < 4) return null;
        var p = PathFor(sha256);
        return File.Exists(p) && new FileInfo(p).Length > 0 ? p : null;
    }

    /// <summary>
    /// 取缓存或转换：返回**缓存 PDF 的绝对路径**；不支持/失败/未启用返回 null。
    /// 入参 content 是归档内容的读取流（由调用方提供，最多读一次）。
    /// </summary>
    public async Task<string?> GetOrConvertAsync(string sha256, string fileName, Func<Stream> content, CancellationToken ct)
    {
        if (!Enabled) return null;
        var cached = TryGetCached(sha256);
        if (cached != null) return cached;

        var ext = (Path.GetExtension(fileName) ?? string.Empty).ToLowerInvariant();
        if (ext is not (".doc" or ".docx" or ".rtf" or ".odt" or ".xls" or ".xlsx" or ".xlsm" or ".ods" or ".ppt" or ".pptx" or ".odp"))
            return null;

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            cached = TryGetCached(sha256);           // 双检：等闸门期间可能已被别人转好
            if (cached != null) return cached;

            var work = Path.Combine(Path.GetTempPath(), "spm-preview", Guid.NewGuid().ToString("N"));
            var inputDir = Path.Combine(work, "in");
            var outDir = Path.Combine(work, "out");
            var profileDir = Path.Combine(work, "profile");
            Directory.CreateDirectory(inputDir);
            Directory.CreateDirectory(outDir);
            Directory.CreateDirectory(profileDir);
            var input = Path.Combine(inputDir, "input" + ext);
            try
            {
                await using (var src = content())
                await using (var fs = File.Create(input))
                    await src.CopyToAsync(fs, ct).ConfigureAwait(false);

                var ok = await RunSofficeAsync(input, outDir, profileDir, ct).ConfigureAwait(false);
                if (!ok) return null;
                var produced = Directory.EnumerateFiles(outDir, "*.pdf").FirstOrDefault();
                if (produced == null) { _log.LogWarning("预览转换未产出 PDF：{File}", fileName); return null; }

                var target = PathFor(sha256);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                // 先写临时再改名：并发/中断都不会留下半截缓存
                var tmp = target + ".tmp-" + Guid.NewGuid().ToString("N").Substring(0, 8);
                File.Copy(produced, tmp, overwrite: true);
                if (File.Exists(target)) File.Delete(target);
                File.Move(tmp, target);
                _log.LogInformation("预览转换完成：{File} → {Target}（{Size:N0} B）", fileName, target, new FileInfo(target).Length);
                return target;
            }
            finally
            {
                try { Directory.Delete(work, recursive: true); } catch { /* 清理失败不影响结果 */ }
            }
        }
        finally { _gate.Release(); }
    }

    private async Task<bool> RunSofficeAsync(string input, string outDir, string profileDir, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = _sofficePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = outDir
        };
        foreach (var a in new[]
                 {
                     "--headless", "--invisible", "--norestore", "--nolockcheck", "--nodefault", "--nofirststartwizard",
                     "-env:UserInstallation=" + new Uri(profileDir + Path.DirectorySeparatorChar).AbsoluteUri,
                     "--convert-to", "pdf", "--outdir", outDir, input
                 })
            psi.ArgumentList.Add(a);

        using var p = new Process { StartInfo = psi };
        try { p.Start(); }
        catch (Exception ex) { _log.LogWarning(ex, "启动 LibreOffice 失败：{Path}", _sofficePath); return false; }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(_timeout);
        var stdout = p.StandardOutput.ReadToEndAsync(cts.Token);
        var stderr = p.StandardError.ReadToEndAsync(cts.Token);
        try
        {
            await p.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { p.Kill(entireProcessTree: true); } catch { }
            _log.LogWarning("预览转换超时（{Sec}s）已终止：{Input}", (int)_timeout.TotalSeconds, Path.GetFileName(input));
            return false;
        }
        if (p.ExitCode != 0)
        {
            _log.LogWarning("预览转换失败（exit={Code}）：{Err}", p.ExitCode, Safe(stderr));
            return false;
        }
        await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
        return true;
    }

    private static string Safe(Task<string> t) => t.IsCompletedSuccessfully ? (t.Result ?? string.Empty).Trim() : string.Empty;

    private string PathFor(string sha256)
    {
        var s = sha256.ToLowerInvariant();
        return Path.Combine(_cacheRoot, s.Substring(0, 2), s.Substring(2, 2), s + ".pdf");
    }
}
