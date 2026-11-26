using System.Text;
using System.Text.Json;

namespace Monitoring.Agent.Storage;

/// <summary>
/// Agent 本地持久化布局。状态文件、待补传批次和坏批次必须物理隔离，
/// 避免游标/sites 等普通 JSON 被上传器误判为采集批次。
/// </summary>
internal sealed class AgentStorageLayout
{
    private static readonly HashSet<string> StateFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "cursors.json", "evtcursors.json", "ulscursors.json", "sites.json", "identity.json"
    };

    private AgentStorageLayout(string rootDirectory)
    {
        RootDirectory = rootDirectory;
        StateDirectory = Path.Combine(rootDirectory, "state");
        QueueDirectory = Path.Combine(rootDirectory, "queue");
        QuarantineDirectory = Path.Combine(rootDirectory, "quarantine");
    }

    public string RootDirectory { get; }
    public string StateDirectory { get; }
    public string QueueDirectory { get; }
    public string QuarantineDirectory { get; }
    public string IisCursorFile => Path.Combine(StateDirectory, "cursors.json");
    public string EventCursorFile => Path.Combine(StateDirectory, "evtcursors.json");
    public string UlsCursorFile => Path.Combine(StateDirectory, "ulscursors.json");
    public string SitesFile => Path.Combine(StateDirectory, "sites.json");
    public string IdentityFile => Path.Combine(StateDirectory, "identity.json");
    /// <summary>最后有效远程配置（AC-07：服务重启后恢复，不丢失）。</summary>
    public string RemoteConfigFile => Path.Combine(StateDirectory, "remote-config.json");

    public static AgentStorageLayout Initialize(string configuredRoot, Action<string>? log = null)
    {
        if (string.IsNullOrWhiteSpace(configuredRoot))
            throw new InvalidOperationException("Agent:SpoolDirectory 不能为空");

        var root = Path.IsPathRooted(configuredRoot)
            ? Path.GetFullPath(configuredRoot)
            : Path.GetFullPath(configuredRoot, AppContext.BaseDirectory);
        var layout = new AgentStorageLayout(root);
        Directory.CreateDirectory(layout.RootDirectory);
        Directory.CreateDirectory(layout.StateDirectory);
        Directory.CreateDirectory(layout.QueueDirectory);
        Directory.CreateDirectory(layout.QuarantineDirectory);
        layout.MigrateLegacyFiles(log);
        return layout;
    }

    private void MigrateLegacyFiles(Action<string>? log)
    {
        // 旧版将状态文件直接放在 spool 根目录。移动采用同卷原子 rename，重复启动幂等。
        foreach (var name in StateFileNames)
        {
            var source = Path.Combine(RootDirectory, name);
            var destination = Path.Combine(StateDirectory, name);
            if (!File.Exists(source)) continue;
            if (File.Exists(destination))
            {
                log?.Invoke($"检测到重复旧状态文件，保留 state 中版本并忽略根目录文件：{source}");
                continue;
            }

            File.Move(source, destination);
            log?.Invoke($"已迁移 Agent 状态文件：{source} -> {destination}");
        }

        // 旧版批次名为 timestamp-guid.json。只有严格符合批次 envelope 的文件才能进入 queue；
        // 其他 JSON 进入 quarantine，绝不能再被上传器循环重试。
        foreach (var source in Directory.EnumerateFiles(RootDirectory, "*.json", SearchOption.TopDirectoryOnly))
        {
            var fileName = Path.GetFileName(source);
            if (StateFileNames.Contains(fileName)) continue;

            string json;
            try { json = File.ReadAllText(source, Encoding.UTF8); }
            catch (Exception ex)
            {
                MoveToQuarantine(source, log, $"旧文件读取失败：{ex.Message}");
                continue;
            }

            if (!BatchJson.IsValid(json))
            {
                MoveToQuarantine(source, log, "旧 JSON 不是有效采集批次");
                continue;
            }

            var targetName = fileName.EndsWith(".batch.json", StringComparison.OrdinalIgnoreCase)
                ? fileName
                : Path.GetFileNameWithoutExtension(fileName) + ".batch.json";
            var destination = UniquePath(QueueDirectory, targetName);
            File.Move(source, destination);
            log?.Invoke($"已迁移旧 spool 批次：{source} -> {destination}");
        }
    }

    private void MoveToQuarantine(string source, Action<string>? log, string reason)
    {
        var name = Path.GetFileNameWithoutExtension(source) + ".bad.json";
        var destination = UniquePath(QuarantineDirectory, name);
        File.Move(source, destination);
        log?.Invoke($"旧 spool 文件已隔离：{source} -> {destination}；原因：{reason}");
    }

    internal static string UniquePath(string directory, string fileName)
    {
        var candidate = Path.Combine(directory, fileName);
        if (!File.Exists(candidate)) return candidate;
        return Path.Combine(directory,
            $"{Path.GetFileNameWithoutExtension(fileName)}-{Guid.NewGuid():N}{Path.GetExtension(fileName)}");
    }
}

internal static class BatchJson
{
    public static bool IsValid(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return false;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            return root.ValueKind == JsonValueKind.Object
                   && root.TryGetProperty("batchId", out var batchId)
                   && batchId.ValueKind == JsonValueKind.String
                   && !string.IsNullOrWhiteSpace(batchId.GetString())
                   && root.TryGetProperty("items", out var items)
                   && items.ValueKind == JsonValueKind.Array;
        }
        catch (JsonException) { return false; }
    }
}

/// <summary>同目录临时文件写完并 flush 后原子替换正式文件。</summary>
internal static class AtomicFile
{
    // 现场实测（2026-09-22）：多线程同时保存游标时，MoveFile(replace) 偶发
    // UnauthorizedAccessException（目标文件在替换瞬间被另一线程打开/替换），
    // 事件日志表现为"保存游标 ulscursors.json 失败：Access to the path is denied"。
    // 这里按目标路径串行化 + 有限重试，保证同一进程内不再自相残杀。
    private static readonly Dictionary<string, SemaphoreSlim> PathGates =
        new(StringComparer.OrdinalIgnoreCase);

    private static SemaphoreSlim GateFor(string path)
    {
        lock (PathGates)
        {
            if (!PathGates.TryGetValue(path, out var gate))
            {
                gate = new SemaphoreSlim(1, 1);
                PathGates[path] = gate;
            }
            return gate;
        }
    }

    public static async Task WriteAllTextAsync(string path, string content, CancellationToken ct = default)
        => await WriteAllBytesAsync(
            path,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(content),
            ct).ConfigureAwait(false);

    public static async Task WriteAllBytesAsync(string path, byte[] bytes, CancellationToken ct = default)
    {
        var directory = Path.GetDirectoryName(path)
            ?? throw new InvalidOperationException($"无法确定文件目录：{path}");
        Directory.CreateDirectory(directory);
        var gate = GateFor(path);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var temp = Path.Combine(directory, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
            try
            {
                await using (var stream = new FileStream(temp, new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                    Options = FileOptions.Asynchronous | FileOptions.WriteThrough
                }))
                {
                    await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
                    await stream.FlushAsync(ct).ConfigureAwait(false);
                    stream.Flush(flushToDisk: true);
                }
                ReplaceWithRetry(temp, path);
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            }
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// 替换目标文件：进程外句柄（杀毒/索引/运维读取）短时占用时重试几次，
    /// 避免一次瞬时占用就丢掉这次游标保存。
    /// </summary>
    private static void ReplaceWithRetry(string temp, string path)
    {
        const int maxAttempts = 5;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(temp, path, overwrite: true);
                return;
            }
            catch (Exception ex) when (attempt < maxAttempts
                                       && ex is UnauthorizedAccessException or IOException)
            {
                Thread.Sleep(50 * attempt);
            }
        }
    }

    public static void WriteAllText(string path, string content)
        => WriteAllTextAsync(path, content).GetAwaiter().GetResult();
}
