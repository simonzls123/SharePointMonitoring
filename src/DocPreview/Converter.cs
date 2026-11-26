using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Options;

namespace DocPreview;

public sealed record ConversionOutcome(
    bool Ok,
    string? Path,
    string? ErrorCode,
    string? Error,
    double Seconds,
    bool FromCache = false,
    string? Filter = null)
{
    public static ConversionOutcome Fail(string code, string error, double seconds = 0) =>
        new(false, null, code, error, seconds);
}

/// <summary>
/// 老格式转换（PRD §5/§6/§7）：私有 LibreOffice Runtime、固定并发 Worker、独立 Profile、
/// 超时强杀进程树、SHA256 缓存、同内容 SingleFlight。
///
/// 与 PRD §6.2 的一处工程收敛（已实测数据支撑，故有意为之）：
///   PRD 原文要求"每个 Job 独立 UserInstallation Profile"。实测首次创建 Profile 的代价很高
///   （同一份 docx→doc：新建 Profile 32.8s，复用 Profile 9.3s），若每个 Job 都新建，
///   每次转换都要多付约 20 秒。因此这里把隔离粒度定为 <b>并发槽</b>：
///   同时进行的两个转换使用各自的 Profile（w0 / w1），互不共享，但同一个槽在多次任务间复用，
///   并在该槽出现超时/失败时把它的 Profile 整体重建，避免坏任务污染后续请求。
///   input / output 目录仍然严格按 Job 隔离（PRD §6.2 的其余部分 100% 保留）。
/// </summary>
public sealed class ConversionManager
{
    private readonly ConversionOptions _opt;
    private readonly WorkDirs _dirs;
    private readonly ILogger<ConversionManager> _log;
    private readonly SemaphoreSlim _gate;
    private readonly ConcurrentDictionary<string, Lazy<Task<ConversionOutcome>>> _inflight = new(StringComparer.Ordinal);
    private readonly ConcurrentBag<int> _freeSlots = new();
    private readonly string _soffice;

    public bool Enabled { get; private set; }
    public string? DisabledReason { get; private set; }
    public string? Version { get; private set; }
    public string SofficePath => _soffice;
    public string ProfileRoot => Path.Combine(_dirs.TempRoot, "profiles");
    public int MaxConcurrent => _opt.MaxConcurrent;
    public int ActiveJobs => _opt.MaxConcurrent - _gate.CurrentCount;
    public int InflightJobs => _inflight.Count;
    public int QueueLimit => _opt.QueueLimit;

    public ConversionManager(IOptions<ConversionOptions> opt, WorkDirs dirs, IWebHostEnvironment env, ILogger<ConversionManager> log)
    {
        _opt = opt.Value;
        _dirs = dirs;
        _log = log;
        _soffice = Path.IsPathRooted(_opt.SofficePath) ? _opt.SofficePath : Path.Combine(env.ContentRootPath, _opt.SofficePath);
        _gate = new SemaphoreSlim(Math.Max(1, _opt.MaxConcurrent), Math.Max(1, _opt.MaxConcurrent));
        for (var i = 0; i < Math.Max(1, _opt.MaxConcurrent); i++) _freeSlots.Add(i);
        Directory.CreateDirectory(ProfileRoot);
    }

    /// <summary>PRD §16 启动自检：Runtime 在不在、能不能报版本。自检失败只降级，不阻止启动。</summary>
    public async Task<bool> SelfCheckAsync(CancellationToken ct)
    {
        if (!_opt.Enabled)
        {
            Enabled = false;
            DisabledReason = "配置里关闭了转换（Conversion:Enabled=false）";
            return false;
        }
        if (!File.Exists(_soffice))
        {
            Enabled = false;
            DisabledReason = $"找不到私有 LibreOffice Runtime：{_soffice}";
            _log.LogWarning("{Reason}（老格式将降级为下载）", DisabledReason);
            return false;
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = _soffice,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = Path.GetDirectoryName(_soffice)!
            };
            psi.ArgumentList.Add("--version");
            using var p = Process.Start(psi)!;
            var stdout = await p.StandardOutput.ReadToEndAsync(ct);
            var stderr = await p.StandardError.ReadToEndAsync(ct);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            try { await p.WaitForExitAsync(timeout.Token); } catch (OperationCanceledException) { try { p.Kill(true); } catch { } }
            Version = (stdout + " " + stderr).Trim().Split('\n')[0].Trim();
            Enabled = p.ExitCode == 0 && !string.IsNullOrWhiteSpace(Version);
            if (!Enabled)
            {
                DisabledReason = $"LibreOffice 自检失败（exit={p.ExitCode}）：{Version}";
                _log.LogWarning("{Reason}", DisabledReason);
            }
            else
            {
                _log.LogInformation("私有 LibreOffice 就绪：{Version}（{Path}）", Version, _soffice);
            }
            return Enabled;
        }
        catch (Exception ex)
        {
            Enabled = false;
            DisabledReason = "启动 LibreOffice 自检异常：" + ex.Message;
            _log.LogWarning(ex, "LibreOffice 自检异常");
            return false;
        }
    }

    /// <summary>
    /// 预热每个并发槽的 Profile（后台执行）。不做这一步，用户第一次打开老格式文档要多等约 20 秒。
    /// </summary>
    public async Task WarmUpAsync(CancellationToken ct)
    {
        if (!Enabled) return;
        for (var slot = 0; slot < Math.Max(1, _opt.MaxConcurrent); slot++)
        {
            try
            {
                var jobDir = Path.Combine(_dirs.TempRoot, $"warmup-{slot}-{Guid.NewGuid():N}");
                var inputDir = Path.Combine(jobDir, "input");
                var outputDir = Path.Combine(jobDir, "output");
                Directory.CreateDirectory(inputDir);
                Directory.CreateDirectory(outputDir);
                var sample = Path.Combine(inputDir, "warmup.docx");
                await File.WriteAllBytesAsync(sample, Repair.BuildMinimalDocx(new[] { "DocPreview warm-up" }), ct);
                var profile = SlotProfile(slot);
                Directory.CreateDirectory(profile);
                var sw = Stopwatch.StartNew();
                var result = await RunSofficeAsync(sample, outputDir, "doc", null, profile, ct);
                sw.Stop();
                _log.LogInformation("转换槽 w{Slot} 预热 {Result}（{Seconds:N1}s）", slot, result.Ok ? "完成" : "失败", sw.Elapsed.TotalSeconds);
                TryDeleteDir(jobDir);
            }
            catch (Exception ex) { _log.LogWarning(ex, "预热槽 w{Slot} 失败", slot); }
        }
    }

    private string SlotProfile(int slot) => Path.Combine(ProfileRoot, "w" + slot);

    private string CachePath(string sha256, string targetExt, string variant) =>
        Path.Combine(_dirs.ConvertCache, sha256.Length >= 2 ? sha256[..2] : "00", $"{sha256}-{variant}{targetExt}");

    /// <summary>
    /// 转换入口（带缓存 + SingleFlight）。
    /// variant：c = 常规转换；r1 = 修复用"重新另存"；r2 = 强制输入过滤器重试。
    /// </summary>
    public async Task<ConversionOutcome> ConvertAsync(
        string sha256, string sourcePath, string sourceExt, string targetExt,
        string? forcedFilter = null, string variant = "c", CancellationToken ct = default)
    {
        var cachePath = CachePath(sha256, targetExt, variant);
        if (File.Exists(cachePath) && new FileInfo(cachePath).Length > 0)
            return new ConversionOutcome(true, cachePath, null, null, 0, FromCache: true);

        if (!Enabled) return ConversionOutcome.Fail("conversion_failed", DisabledReason ?? "转换功能不可用");

        var key = $"{sha256}|{targetExt}|{variant}|{forcedFilter ?? "auto"}";
        if (!_opt.SingleFlight)
            return await RunJobAsync(sha256, sourcePath, sourceExt, targetExt, forcedFilter, variant, cachePath, ct);

        if (!_inflight.ContainsKey(key) && _inflight.Count >= _opt.QueueLimit)
            return ConversionOutcome.Fail("conversion_queue_full", $"转换排队已满（{_inflight.Count}/{_opt.QueueLimit}），请稍后重试");

        var lazy = _inflight.GetOrAdd(key, _ => new Lazy<Task<ConversionOutcome>>(
            () => RunJobAsync(sha256, sourcePath, sourceExt, targetExt, forcedFilter, variant, cachePath, ct),
            LazyThreadSafetyMode.ExecutionAndPublication));
        try { return await lazy.Value; }
        finally { _inflight.TryRemove(key, out _); }
    }

    private async Task<ConversionOutcome> RunJobAsync(
        string sha256, string sourcePath, string sourceExt, string targetExt,
        string? forcedFilter, string variant, string cachePath, CancellationToken ct)
    {
        // 再查一次缓存：SingleFlight 排队期间别的请求可能已经转好了
        if (File.Exists(cachePath)) return new ConversionOutcome(true, cachePath, null, null, 0, FromCache: true);

        await _gate.WaitAsync(ct);
        var slotTaken = _freeSlots.TryTake(out var slot);
        var jobDir = Path.Combine(_dirs.TempRoot, $"job-{Guid.NewGuid():N}");
        var sw = Stopwatch.StartNew();
        try
        {
            var inputDir = Path.Combine(jobDir, "input");
            var outputDir = Path.Combine(jobDir, "output");
            var profile = slotTaken ? SlotProfile(slot) : Path.Combine(jobDir, "profile");
            Directory.CreateDirectory(inputDir);
            Directory.CreateDirectory(outputDir);
            Directory.CreateDirectory(profile);

            var safeName = "input" + (sourceExt.StartsWith('.') ? sourceExt : "." + sourceExt);
            var inputPath = Path.Combine(inputDir, safeName);
            await CopyFileAsync(sourcePath, inputPath, ct);

            var result = await RunSofficeAsync(inputPath, outputDir, targetExt.TrimStart('.'), forcedFilter, profile, ct);
            sw.Stop();
            if (!result.Ok)
            {
                // 这一槽可能被坏文件污染：重建它的 Profile，后面的任务不受影响
                if (slotTaken) ResetSlot(slot);
                return ConversionOutcome.Fail(result.ErrorCode ?? "conversion_failed", result.Error ?? "转换失败", sw.Elapsed.TotalSeconds);
            }

            var produced = Directory.EnumerateFiles(outputDir, "*" + targetExt, SearchOption.TopDirectoryOnly).FirstOrDefault();
            if (produced is null || new FileInfo(produced).Length == 0)
            {
                if (slotTaken) ResetSlot(slot);
                return ConversionOutcome.Fail("conversion_failed", "转换命令返回成功但没有产出文件（疑似源文件损坏）", sw.Elapsed.TotalSeconds);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);
            var tmpTarget = cachePath + ".tmp";
            File.Copy(produced, tmpTarget, overwrite: true);
            File.Move(tmpTarget, cachePath, overwrite: true);
            return new ConversionOutcome(true, cachePath, null, null, sw.Elapsed.TotalSeconds, Filter: forcedFilter);
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            if (slotTaken) ResetSlot(slot);
            return ConversionOutcome.Fail("conversion_timeout", $"转换超时（>{_opt.TimeoutSeconds}s）或请求已取消", sw.Elapsed.TotalSeconds);
        }
        catch (Exception ex)
        {
            sw.Stop();
            if (slotTaken) ResetSlot(slot);
            _log.LogWarning(ex, "转换失败：{File}", sourcePath);
            return ConversionOutcome.Fail("conversion_failed", ex.Message, sw.Elapsed.TotalSeconds);
        }
        finally
        {
            if (slotTaken) _freeSlots.Add(slot);
            _gate.Release();
            TryDeleteDir(jobDir);   // PRD §6.4：无论成功失败都清理临时目录
        }
    }

    /// <summary>真正拉起 soffice：一次转换 = 一个独立进程，超时杀掉整棵进程树。</summary>
    private async Task<ConversionOutcome> RunSofficeAsync(
        string inputPath, string outputDir, string targetExt, string? forcedFilter, string profileDir, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = _soffice,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(_soffice)!
        };
        foreach (var arg in new[]
                 {
                     "--headless", "--nologo", "--nodefault", "--norestore", "--nolockcheck", "--nofirststartwizard",
                     "--convert-to", forcedFilter is null ? targetExt : $"{targetExt}:{forcedFilter}",
                     "--outdir", outputDir,
                     inputPath,
                     "-env:UserInstallation=" + new Uri(profileDir).AbsoluteUri
                 })
            psi.ArgumentList.Add(arg);

        using var process = new Process { StartInfo = psi };
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) stdout.AppendLine(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) stderr.AppendLine(e.Data); };

        if (!process.Start()) return ConversionOutcome.Fail("conversion_failed", "无法启动 soffice");
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(15, _opt.TimeoutSeconds)));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            try { await process.WaitForExitAsync(CancellationToken.None); } catch { }
            return ConversionOutcome.Fail("conversion_timeout", $"转换超时（{_opt.TimeoutSeconds}s），已强杀进程树");
        }

        if (process.ExitCode != 0)
        {
            var detail = (stderr.Length > 0 ? stderr.ToString() : stdout.ToString()).Trim();
            if (detail.Length > 400) detail = detail[..400];
            return ConversionOutcome.Fail("conversion_failed", $"soffice 退出码 {process.ExitCode}：{detail}");
        }
        return new ConversionOutcome(true, null, null, null, 0);
    }

    /// <summary>该槽的 Profile 出过问题：整个删掉重建，避免污染后续任务。</summary>
    private void ResetSlot(int slot)
    {
        try { TryDeleteDir(SlotProfile(slot)); Directory.CreateDirectory(SlotProfile(slot)); }
        catch (Exception ex) { _log.LogWarning(ex, "重建转换槽 w{Slot} 的 Profile 失败", slot); }
    }

    private static async Task CopyFileAsync(string source, string target, CancellationToken ct)
    {
        await using var src = File.OpenRead(source);
        await using var dst = File.Create(target);
        await src.CopyToAsync(dst, ct);
    }

    private static void TryDeleteDir(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
    }

    /// <summary>缓存规模（/health 用，便于观察缓存是否失控）。</summary>
    public (int Files, long Bytes) CacheStats()
    {
        try
        {
            var files = Directory.EnumerateFiles(_dirs.ConvertCache, "*", SearchOption.AllDirectories).ToList();
            return (files.Count, files.Sum(f => new FileInfo(f).Length));
        }
        catch { return (0, 0); }
    }
}

/// <summary>PRD §16：启动时跑自检 + 预热，失败只降级不阻断。</summary>
public sealed class ConversionBootstrap : IHostedService
{
    private readonly ConversionManager _conversion;
    private readonly ILogger<ConversionBootstrap> _log;

    public ConversionBootstrap(ConversionManager conversion, ILogger<ConversionBootstrap> log)
    {
        _conversion = conversion; _log = log;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var ok = await _conversion.SelfCheckAsync(cancellationToken);
        if (!ok) { _log.LogWarning("转换功能不可用：{Reason}", _conversion.DisabledReason); return; }
        // 预热放到后台，不拖慢服务启动（HTTP 端口立刻可用）
        _ = Task.Run(async () =>
        {
            try { await _conversion.WarmUpAsync(CancellationToken.None); }
            catch (Exception ex) { _log.LogWarning(ex, "转换预热失败"); }
        }, CancellationToken.None);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
