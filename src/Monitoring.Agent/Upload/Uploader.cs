using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Monitoring.Agent.Storage;

namespace Monitoring.Agent.Upload;

public enum UploadFailureKind
{
    None,
    Transient,
    Authentication,
    Permanent,
    /// <summary>环境/权限/版本问题（229/208/2812/18456 等）：保留 FIFO、降频重试、高优先级告警，不隔离（总 PRD v2 10.5）。</summary>
    BlockedConfiguration,
    /// <summary>身份冲突/安全绑定失败：停止源采集，保持控制核心在线（总 PRD v2 10.5）。</summary>
    ServiceBlocked
}

public readonly record struct UploadAttemptResult(
    bool Delivered,
    UploadFailureKind FailureKind = UploadFailureKind.None,
    HttpStatusCode? StatusCode = null,
    string? Detail = null)
{
    public static UploadAttemptResult Success() => new(true);
    public static UploadAttemptResult Failure(UploadFailureKind kind, HttpStatusCode? statusCode = null, string? detail = null)
        => new(false, kind, statusCode, detail);
}

/// <summary>上传客户端抽象，返回可判定重试/隔离策略的结果。</summary>
public interface IUploadClient
{
    Task<UploadAttemptResult> SendAsync(string batchJson, CancellationToken ct = default);
}

/// <summary>
/// 基于 HttpClient 的上传实现（POST /api/ingest/batch，带 Agent Token）。
/// 只对网络错误、408/429/5xx 做退避重试；认证/配置错误和永久坏请求立即返回给 spool 层处理。
/// </summary>
public sealed class HttpUploadClient : IUploadClient
{
    private readonly HttpClient _http;
    private readonly string _token;
    private readonly int _maxAttempts;
    private readonly long _gzipThresholdBytes;
    private readonly Action<string>? _log;

    public HttpUploadClient(HttpClient http, string baseUrl, string token,
        int timeoutSeconds = 30, int maxAttempts = 3, long gzipThresholdBytes = 1024, Action<string>? log = null)
    {
        _http = http;
        _http.BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/");
        _http.Timeout = TimeSpan.FromSeconds(Math.Max(5, timeoutSeconds));
        _token = token;
        _maxAttempts = Math.Max(1, maxAttempts);
        _gzipThresholdBytes = gzipThresholdBytes;
        _log = log;
    }

    public async Task<UploadAttemptResult> SendAsync(string batchJson, CancellationToken ct = default)
    {
        var raw = Encoding.UTF8.GetBytes(batchJson);
        var useGzip = raw.LongLength >= _gzipThresholdBytes;
        var body = useGzip ? Gzip(raw) : raw;
        UploadAttemptResult last = UploadAttemptResult.Failure(UploadFailureKind.Transient);

        for (var attempt = 1; attempt <= _maxAttempts; attempt++)
        {
            try
            {
                using var content = new ByteArrayContent(body);
                content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
                if (useGzip) content.Headers.ContentEncoding.Add("gzip");
                content.Headers.Add("X-Agent-Token", _token);
                using var req = new HttpRequestMessage(HttpMethod.Post, "api/ingest/batch") { Content = content };
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

                using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode) return UploadAttemptResult.Success();

                var detail = await SafeReadAsync(resp, ct).ConfigureAwait(false);
                var kind = Classify(resp.StatusCode);
                last = UploadAttemptResult.Failure(kind, resp.StatusCode, detail);
                _log?.Invoke($"上传返回 {(int)resp.StatusCode}（第 {attempt}/{_maxAttempts} 次，{kind}）");
                if (kind != UploadFailureKind.Transient) return last;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return UploadAttemptResult.Failure(UploadFailureKind.Transient, detail: "操作已取消");
            }
            catch (Exception ex)
            {
                last = UploadAttemptResult.Failure(UploadFailureKind.Transient, detail: ex.Message);
                _log?.Invoke($"上传异常（第 {attempt}/{_maxAttempts} 次）：{ex.Message}");
            }

            if (attempt < _maxAttempts)
            {
                try { await Task.Delay(TimeSpan.FromSeconds(attempt * 2), ct).ConfigureAwait(false); }
                catch (OperationCanceledException)
                {
                    return UploadAttemptResult.Failure(UploadFailureKind.Transient, detail: "重试等待已取消");
                }
            }
        }
        return last;
    }

    private static UploadFailureKind Classify(HttpStatusCode statusCode)
    {
        var code = (int)statusCode;
        if (statusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound
            or HttpStatusCode.MethodNotAllowed or HttpStatusCode.Conflict)
            return UploadFailureKind.Authentication;
        if (statusCode == HttpStatusCode.RequestTimeout || code == 425 || code == 429 || code >= 500)
            return UploadFailureKind.Transient;
        return UploadFailureKind.Permanent;
    }

    private static async Task<string?> SafeReadAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return text.Length <= 1000 ? text : text[..1000];
        }
        catch { return null; }
    }

    private static byte[] Gzip(byte[] data)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            gz.Write(data, 0, data.Length);
        return ms.ToArray();
    }
}

/// <summary>当前批次在本轮结束时的持久化状态。</summary>
public enum BatchDisposition
{
    Delivered,
    SpooledDurably,
    QuarantinedDurably,
    FailedBeforeDurable
}

public readonly record struct BatchUploadResult(BatchDisposition Disposition, string? Detail = null)
{
    public bool IsDurable => Disposition != BatchDisposition.FailedBeforeDurable;
    public bool Delivered => Disposition == BatchDisposition.Delivered;
}

/// <summary>只管理 queue/*.batch.json(.gz)；新批次 gzip 落盘，状态文件不在本目录，也不会被枚举。</summary>
public sealed class LocalSpoolStore
{
    private readonly string _dir;
    private readonly string _quarantineDir;
    private readonly int _maxFiles;
    private readonly long _maxBytes;
    private readonly long _minFreeBytes;
    private readonly Action<string>? _log;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private int _pendingCount;
    private long _pendingBytes;

    // R2：内存有序索引（按文件名=时间序），构造时枚举一次，写入/删除同步维护；排空不再全目录枚举（消除 O(n²)）。
    private readonly object _indexLock = new();
    private readonly SortedDictionary<string, long> _pendingIndex = new(StringComparer.OrdinalIgnoreCase);

    // quarantine 内存计数 + 阈值告警（R2）。
    private int _quarantineCount;
    private long _quarantineBytes;
    private const int QuarantineWarnFileCount = 5000;
    private const long QuarantineWarnBytes = 2L * 1024 * 1024 * 1024;

    public LocalSpoolStore(string directory, int maxFiles = 0, long maxBytes = 0,
        string? quarantineDirectory = null, Action<string>? log = null, long minFreeBytes = 0)
    {
        _dir = directory;
        _quarantineDir = quarantineDirectory ?? Path.Combine(directory, "quarantine");
        _maxFiles = Math.Max(0, maxFiles); // 0 = 不按文件数限流，只使用字节容量护栏
        _maxBytes = Math.Max(0, maxBytes);
        _minFreeBytes = Math.Max(0, minFreeBytes);
        _log = log;
        Directory.CreateDirectory(_dir);
        Directory.CreateDirectory(_quarantineDir);

        var existing = EnumeratePending().Select(path => new FileInfo(path)).ToList();
        _pendingCount = existing.Count;
        _pendingBytes = existing.Aggregate(0L, static (total, file) =>
            total > long.MaxValue - file.Length ? long.MaxValue : total + file.Length);
        lock (_indexLock)
            foreach (var file in existing)
                _pendingIndex[Path.GetFullPath(file.FullName)] = file.Length;

        // quarantine 启动盘点（用于容量告警）。
        try
        {
            foreach (var f in Directory.EnumerateFiles(_quarantineDir, "*", SearchOption.TopDirectoryOnly))
            {
                _quarantineCount++;
                _quarantineBytes += new FileInfo(f).Length;
            }
        }
        catch { /* 目录不存在/无权限时保持 0 */ }
    }

    public async Task<string> WriteAsync(string json, CancellationToken ct = default)
    {
        if (!BatchJson.IsValid(json))
            throw new InvalidDataException("拒绝写入 spool：JSON 不符合 batchId/items 批次格式");
        var compressed = Gzip(Encoding.UTF8.GetBytes(json));
        if (_maxBytes > 0 && compressed.LongLength > _maxBytes)
            throw new IOException($"单批次大小超过 spool 上限 {_maxBytes} bytes");

        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var count = Volatile.Read(ref _pendingCount);
            var bytes = Interlocked.Read(ref _pendingBytes);
            if (_maxFiles > 0 && count >= _maxFiles)
                throw new IOException($"spool 已达到批次数容量 {_maxFiles}，为避免丢数据已暂停接收新批次");
            if (_maxBytes > 0 && bytes > _maxBytes - compressed.LongLength)
                throw new IOException($"spool 已达到字节容量 {_maxBytes}，为避免丢数据已暂停接收新批次");
            EnsureDiskReserve(compressed.LongLength);

            var file = Path.Combine(_dir, $"{DateTime.UtcNow:yyyyMMddHHmmssfff}-{Guid.NewGuid():N}.batch.json.gz");
            await AtomicFile.WriteAllBytesAsync(file, compressed, ct).ConfigureAwait(false);
            lock (_indexLock) _pendingIndex[Path.GetFullPath(file)] = compressed.LongLength;
            Interlocked.Increment(ref _pendingCount);
            Interlocked.Add(ref _pendingBytes, compressed.LongLength);
            return file;
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<string> WriteQuarantineAsync(string json, string reason, CancellationToken ct = default)
    {
        var file = AgentStorageLayout.UniquePath(_quarantineDir,
            $"{DateTime.UtcNow:yyyyMMddHHmmssfff}-{Guid.NewGuid():N}.bad.json");
        var bytes = Encoding.UTF8.GetByteCount(json);
        await AtomicFile.WriteAllTextAsync(file, json, ct).ConfigureAwait(false);
        _quarantineCount++;
        _quarantineBytes += bytes;
        WarnIfQuarantineLarge();
        _log?.Invoke($"批次已隔离到 {file}；原因：{reason}");
        return file;
    }

    /// <summary>quarantine 容量告警（R2）：达到阈值只告警，不自动删除（总 PRD v2 10.3）。</summary>
    private void WarnIfQuarantineLarge()
    {
        if (_quarantineCount >= QuarantineWarnFileCount || _quarantineBytes >= QuarantineWarnBytes)
        {
            _log?.Invoke(
                $"quarantine 容量告警：{_quarantineCount} 个文件 / {_quarantineBytes} bytes，达到阈值（{QuarantineWarnFileCount} 文件 / {QuarantineWarnBytes} bytes）—— 请管理员导出处置，quarantine 不会自动删除");
        }
    }

    public string MoveToQuarantine(string file, string reason)
    {
        var length = File.Exists(file) ? new FileInfo(file).Length : 0;
        var fileName = Path.GetFileName(file);
        var name = fileName.EndsWith(".batch.json.gz", StringComparison.OrdinalIgnoreCase)
            ? fileName[..^".batch.json.gz".Length] + ".bad.json.gz"
            : Path.GetFileNameWithoutExtension(file) + ".bad.json";
        var destination = AgentStorageLayout.UniquePath(_quarantineDir, name);
        File.Move(file, destination);
        lock (_indexLock) _pendingIndex.Remove(Path.GetFullPath(file));
        DecrementPending(length);
        _quarantineCount++;
        _quarantineBytes += length;
        WarnIfQuarantineLarge();
        _log?.Invoke($"spool 批次已隔离到 {destination}；原因：{reason}");
        return destination;
    }

    /// <summary>从内存索引取最旧 max 个待发文件（R2：不再全目录枚举）。</summary>
    public IEnumerable<string> Pending(int max = int.MaxValue)
    {
        lock (_indexLock)
            return _pendingIndex.Keys.Take(Math.Max(1, max)).ToArray();
    }

    private IEnumerable<string> EnumeratePending()
        => Directory.EnumerateFiles(_dir, "*", SearchOption.TopDirectoryOnly)
            .Where(f => f.EndsWith(".batch.json", StringComparison.OrdinalIgnoreCase)
                        || f.EndsWith(".batch.json.gz", StringComparison.OrdinalIgnoreCase));

    private void EnsureDiskReserve(long incomingBytes)
    {
        if (_minFreeBytes <= 0) return;
        try
        {
            var fullPath = Path.GetFullPath(_dir);
            var root = Path.GetPathRoot(fullPath)
                       ?? throw new IOException($"无法确定 spool 所在卷：{fullPath}");
            var available = new DriveInfo(root).AvailableFreeSpace;
            if (available < incomingBytes || available - incomingBytes < _minFreeBytes)
            {
                var usable = Math.Max(0, available - _minFreeBytes);
                throw new IOException(
                    $"spool 动态容量不足：卷可用 {available} bytes，必须保留 {_minFreeBytes} bytes，当前最多还能写 {usable} bytes");
            }
        }
        catch (IOException) { throw; }
        catch (Exception ex) when (ex is UnauthorizedAccessException or ArgumentException)
        {
            throw new IOException($"无法读取 spool 所在卷的剩余空间，为避免占满磁盘已暂停写入：{ex.Message}", ex);
        }
    }

    public async Task<string> ReadAsync(string file, CancellationToken ct = default)
    {
        if (!file.EndsWith(".gz", StringComparison.OrdinalIgnoreCase))
            return await File.ReadAllTextAsync(file, Encoding.UTF8, ct).ConfigureAwait(false);

        await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 64 * 1024, useAsync: true);
        await using var gzip = new GZipStream(stream, CompressionMode.Decompress, leaveOpen: false);
        using var reader = new StreamReader(gzip, Encoding.UTF8);
        return await reader.ReadToEndAsync(ct).ConfigureAwait(false);
    }

    public void Remove(string file)
    {
        if (!File.Exists(file)) return;
        var length = new FileInfo(file).Length;
        File.Delete(file);
        lock (_indexLock) _pendingIndex.Remove(Path.GetFullPath(file));
        DecrementPending(length);
    }

    private void DecrementPending(long length)
    {
        if (Interlocked.Decrement(ref _pendingCount) < 0)
            Interlocked.Exchange(ref _pendingCount, 0);
        var remaining = Interlocked.Add(ref _pendingBytes, -Math.Max(0, length));
        if (remaining < 0) Interlocked.Exchange(ref _pendingBytes, 0);
    }

    public int Count => Math.Max(0, Volatile.Read(ref _pendingCount));

    public long Bytes => Math.Max(0, Interlocked.Read(ref _pendingBytes));

    private static byte[] Gzip(byte[] data)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
            gzip.Write(data, 0, data.Length);
        return output.ToArray();
    }
}

/// <summary>
/// 可配置在当前批次前补传有限数量历史批次；生产日志循环设为 0，实时批次优先，追平后再连续补传。
/// 只有 Delivered/Spooled/Quarantined 才算“可提交游标”；
/// 如果连本地可靠落盘都失败，则返回 FailedBeforeDurable。
/// </summary>
public sealed class BatchUploader
{
    private readonly IUploadClient _client;
    private readonly LocalSpoolStore _spool;
    private readonly Action<string>? _log;
    private readonly int _recoveryBatchesBeforeLive;
    private readonly int _offlineRetrySeconds;
    private readonly bool _spoolBeforeDelivery;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private DateTime _offlineUntilUtc;

    public BatchUploader(IUploadClient client, LocalSpoolStore spool, Action<string>? log = null,
        int recoveryBatchesBeforeLive = 1, int offlineRetrySeconds = 0, bool spoolBeforeDelivery = false)
    {
        _client = client;
        _spool = spool;
        _log = log;
        _recoveryBatchesBeforeLive = Math.Max(0, recoveryBatchesBeforeLive);
        _offlineRetrySeconds = Math.Max(0, offlineRetrySeconds);
        _spoolBeforeDelivery = spoolBeforeDelivery;
    }

    public async Task<BatchUploadResult> UploadAsync(string batchJson, CancellationToken ct = default)
    {
        if (_spoolBeforeDelivery)
        {
            try
            {
                await _spool.WriteAsync(batchJson, ct).ConfigureAwait(false);
                return new BatchUploadResult(BatchDisposition.SpooledDurably, "批次已进入本地可靠队列");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
            {
                _log?.Invoke($"批次未能进入本地可靠队列，源游标不得推进：{ex.Message}");
                return new BatchUploadResult(BatchDisposition.FailedBeforeDurable, ex.Message);
            }
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_recoveryBatchesBeforeLive > 0 && DateTime.UtcNow >= _offlineUntilUtc)
                await FlushSpoolCoreAsync(_recoveryBatchesBeforeLive, ct).ConfigureAwait(false);

            UploadAttemptResult result;
            if (DateTime.UtcNow < _offlineUntilUtc)
            {
                result = UploadAttemptResult.Failure(
                    UploadFailureKind.Transient,
                    detail: $"中心冷却至 {_offlineUntilUtc:O}");
            }
            else
            {
                result = await _client.SendAsync(batchJson, ct).ConfigureAwait(false);
                if (result.Delivered)
                {
                    _offlineUntilUtc = DateTime.MinValue;
                    return new BatchUploadResult(BatchDisposition.Delivered);
                }
                SetOfflineCooldown(result);
            }

            return await PersistFailedBatchAsync(batchJson, result, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task<int> FlushSpoolAsync(CancellationToken ct = default)
        => FlushSpoolAsync(int.MaxValue, ct);

    public async Task<int> FlushSpoolAsync(int maxBatches, CancellationToken ct = default)
    {
        if (maxBatches <= 0 || DateTime.UtcNow < _offlineUntilUtc) return 0;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try { return await FlushSpoolCoreAsync(maxBatches, ct).ConfigureAwait(false); }
        finally { _gate.Release(); }
    }

    private async Task<int> FlushSpoolCoreAsync(int maxBatches, CancellationToken ct)
    {
        var delivered = 0;
        foreach (var file in _spool.Pending(maxBatches))
        {
            string json;
            try
            {
                json = await _spool.ReadAsync(file, ct).ConfigureAwait(false);
                if (!BatchJson.IsValid(json))
                {
                    _spool.MoveToQuarantine(file, "队列文件不是有效 batchId/items JSON");
                    continue;
                }
            }
            catch (OperationCanceledException) { return delivered; }
            catch (Exception ex)
            {
                try { _spool.MoveToQuarantine(file, $"读取失败：{ex.Message}"); }
                catch (Exception moveEx) { _log?.Invoke($"坏批次读取和隔离均失败：{moveEx.Message}"); }
                continue;
            }

            var result = await _client.SendAsync(json, ct).ConfigureAwait(false);
            if (result.Delivered)
            {
                _spool.Remove(file);
                delivered++;
                _offlineUntilUtc = DateTime.MinValue;
                continue;
            }
            if (result.FailureKind == UploadFailureKind.Permanent)
            {
                _spool.MoveToQuarantine(file,
                    $"中心永久拒绝：{(int?)result.StatusCode} {result.Detail}");
                continue;
            }

            SetOfflineCooldown(result);
            break; // 中心暂不可用或身份配置错误，保留当前及后续批次
        }
        return delivered;
    }

    private async Task<BatchUploadResult> PersistFailedBatchAsync(
        string batchJson, UploadAttemptResult result, CancellationToken ct)
    {
        try
        {
            if (result.FailureKind == UploadFailureKind.Permanent)
            {
                await _spool.WriteQuarantineAsync(batchJson,
                    $"中心永久拒绝：{(int?)result.StatusCode} {result.Detail}", ct).ConfigureAwait(false);
                return new BatchUploadResult(BatchDisposition.QuarantinedDurably, result.Detail);
            }

            await _spool.WriteAsync(batchJson, ct).ConfigureAwait(false);
            _log?.Invoke($"批次未送达，已 gzip 落入 spool（当前待补传 {_spool.Count} 个，{_spool.Bytes} bytes）");
            return new BatchUploadResult(BatchDisposition.SpooledDurably, result.Detail);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            _log?.Invoke($"批次既未送达也未能可靠落盘：{ex.Message}");
            return new BatchUploadResult(BatchDisposition.FailedBeforeDurable, ex.Message);
        }
    }

    private void SetOfflineCooldown(UploadAttemptResult result)
    {
        if (result.Delivered || result.FailureKind == UploadFailureKind.Permanent || _offlineRetrySeconds <= 0)
            return;
        _offlineUntilUtc = DateTime.UtcNow.AddSeconds(_offlineRetrySeconds);
    }
}
