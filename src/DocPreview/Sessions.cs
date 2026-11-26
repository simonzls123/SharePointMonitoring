using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace DocPreview;

/// <summary>一次预览/编辑会话（PRD §3.2、§11.3）：业务凭证只在内存里，浏览器只有随机 token。</summary>
public sealed class PreviewSession
{
    public required string Token { get; init; }
    public required string Caller { get; init; }
    public required string User { get; init; }
    public required string Name { get; init; }
    public required string Mode { get; init; }
    public required string ReadUrl { get; init; }
    public string? WriteUrl { get; init; }
    public Dictionary<string, string> Headers { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.Now;
    public required DateTimeOffset ExpiresAt { get; init; }

    // —— 运行期状态：只在本进程内存里，不落盘 ——
    /// <summary>取原件的去重任务（同一个会话的多次 Range 请求不会重复回源）。</summary>
    public Task<MaterializedFile>? SourceTask { get; set; }
    public string? SourceSha256 { get; set; }
    public long SourceSize { get; set; }
    /// <summary>最终要渲染的文件（可能 = 原件、转换产物、修复产物）。</summary>
    public RenderedFile? Rendered { get; set; }
    /// <summary>并发去重：同一会话同时只解析一次。</summary>
    public SemaphoreSlim ResolveGate { get; } = new(1, 1);

    public bool IsEdit => string.Equals(Mode, "edit", StringComparison.OrdinalIgnoreCase);
    public bool Expired => DateTimeOffset.Now >= ExpiresAt;
    public string Extension => Path.GetExtension(Name).ToLowerInvariant();
}

/// <summary>回源得到的原件：落在工作目录里的临时文件（PRD §11：正式文件不长期保存）。</summary>
public sealed record MaterializedFile(string Path, string Sha256, long Size, string FileName, string? UpstreamContentType);

/// <summary>实际交给 Viewer 的文件 + 健康状态（PRD §8、§12：Health = ok/converted/repaired/salvaged/unreadable）。</summary>
public sealed record RenderedFile(string Path, string FileName, string ContentType, string Viewer, string Health, string Note);

public sealed class SessionStore
{
    private readonly ConcurrentDictionary<string, PreviewSession> _map = new(StringComparer.Ordinal);
    private readonly PreviewOptions _opt;

    public SessionStore(IOptions<PreviewOptions> opt) => _opt = opt.Value;

    public int Count => _map.Count;

    public PreviewSession Create(
        string caller, string user, string name, string readUrl, string? writeUrl,
        Dictionary<string, string>? headers, string mode, int? ttlSeconds)
    {
        var ttl = Math.Clamp(ttlSeconds ?? _opt.SessionTtlSeconds, 60, _opt.MaxSessionTtlSeconds);
        var session = new PreviewSession
        {
            Token = NewToken(),
            Caller = caller,
            User = user,
            Name = name,
            Mode = string.Equals(mode, "edit", StringComparison.OrdinalIgnoreCase) ? "edit" : "view",
            ReadUrl = readUrl,
            WriteUrl = string.IsNullOrWhiteSpace(writeUrl) ? null : writeUrl,
            ExpiresAt = DateTimeOffset.Now.AddSeconds(ttl),
            Headers = new Dictionary<string, string>(headers ?? new(), StringComparer.OrdinalIgnoreCase)
        };
        _map[session.Token] = session;
        return session;
    }

    public bool TryGet(string? token, out PreviewSession session)
    {
        session = null!;
        if (string.IsNullOrWhiteSpace(token)) return false;
        if (!_map.TryGetValue(token!, out var found) || found is null) return false;
        if (found.Expired) { _map.TryRemove(token!, out _); return false; }
        session = found;
        return true;
    }

    public bool Remove(string token) => _map.TryRemove(token, out _);

    public void Sweep()
    {
        foreach (var pair in _map)
            if (pair.Value.Expired) _map.TryRemove(pair.Key, out _);
    }

    /// <summary>写回成功后丢弃原件缓存，保证后续打开看到的是新内容。</summary>
    public void InvalidateContent(string token)
    {
        if (_map.TryGetValue(token, out var s) && s is not null)
        {
            s.SourceTask = null;
            s.SourceSha256 = null;
            s.Rendered = null;
        }
    }

    private static string NewToken()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        return Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');
    }
}

/// <summary>定期清理过期会话与孤儿工作目录（PRD §16 的轻量自检的一部分）。</summary>
public sealed class SessionSweeper : BackgroundService
{
    private readonly SessionStore _store;
    private readonly WorkDirs _dirs;
    private readonly ILogger<SessionSweeper> _log;

    public SessionSweeper(SessionStore store, WorkDirs dirs, ILogger<SessionSweeper> log)
    {
        _store = store; _dirs = dirs; _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                _store.Sweep();
                _dirs.CleanOrphans(TimeSpan.FromHours(6));
            }
            catch (Exception ex) { _log.LogWarning(ex, "清理任务失败"); }
            await Task.Delay(TimeSpan.FromMinutes(5), stoppingToken);
        }
    }
}

/// <summary>审计：JSON Lines 追加写。<b>只留痕，不留内容</b>（PRD §12）。</summary>
public sealed class AuditLog
{
    private readonly string _dir;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly ILogger<AuditLog> _log;

    public AuditLog(IOptions<PreviewOptions> opt, IWebHostEnvironment env, ILogger<AuditLog> log)
    {
        _log = log;
        var configured = opt.Value.AuditPath;
        _dir = Path.IsPathRooted(configured) ? configured : Path.Combine(env.ContentRootPath, configured);
        try { System.IO.Directory.CreateDirectory(_dir); } catch (Exception ex) { _log.LogWarning(ex, "审计目录创建失败：{Dir}", _dir); }
    }

    public string Directory => _dir;

    public async Task WriteAsync(string caller, string user, string name, string action, string? health,
        string result, long? size, string? clientIp, long? elapsedMs, string? detail = null, string? userAgent = null)
    {
        var entry = new
        {
            ts = DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:sszzz"),
            caller,
            user,
            name,
            action,
            health,
            result,
            size,
            elapsedMs,
            clientIp,
            userAgent,
            detail
        };
        var line = JsonSerializer.Serialize(entry);
        var file = Path.Combine(_dir, $"audit-{DateTimeOffset.Now:yyyyMM}.jsonl");
        await _lock.WaitAsync();
        try
        {
            await File.AppendAllTextAsync(file, line + Environment.NewLine, new UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            // 审计失败绝不能影响预览
            _log.LogWarning(ex, "写审计失败：{File}", file);
        }
        finally { _lock.Release(); }
    }
}
