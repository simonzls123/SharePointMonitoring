using Archive.Core.Abstractions;
using Archive.Core.Models;
using System.Security.Cryptography;
using System.Text;

namespace Archive.Core.Storage;

/// <summary>
/// 基于本地/共享目录的归档存储实现（SMB/NAS/廉价磁盘共享）。对应设计文档 29.4 / 29.8。
/// 每个 archiveId 对应 {id}.bin（正文）、{id}.json（Manifest）、{id}.staging（临时）。
/// 先写 staging，校验通过后 Commit 为 .bin，保证「未完成校验前不产生正式归档文件」。
/// </summary>
public sealed class LocalArchiveStorage : IArchiveStorage
{
    private readonly string _root;
    // 读取时按顺序回退的根目录（[0] 就是 _root）。现场事故（2026-09-22）：
    // 管理页把"存储根目录"从 C:\SharePointMonitoring\Archive 改成共享 UNC 后，
    // 新归档正常，但**之前归档的 1800 多个文件全部 404** —— 因为本类是按"配置的根目录 + 分片子目录"
    // 重新算路径的，DB 里记录的 storagePath 只是信息字段，不参与解析。
    // 于是这里支持"回退根目录"：写只用主根，读按主根 → 回退根依次查找。
    private readonly string[] _readRoots;

    /// <summary>
    /// 中心随 claim 下发的"该条目当初写入的绝对路径"（archive_item.storage_path / manifest_path，
    /// 以及去重条目的 canonical 路径）。**放在最前面查**：
    /// 现场（2026-09-23）存储根从 `C:\SharePointMonitoring\Archive` 换到共享 UNC 后，
    /// 老归档的 canonical 内容还留在旧根里；没有配 StorageRootFallbacks 的 Agent
    /// 按"当前根 + 分片目录"重算路径 → 找不到 → 还原报 FileNotFound（实测连错 3 次才靠另一台
    /// 配了 fallback 的 Agent 补上）。按记录路径读，就不需要每台 Agent 手工维护历史根清单。
    /// </summary>
    private readonly Dictionary<string, string> _explicitContent = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _explicitManifest = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>下发的 .ref 引用文件路径：换根之后 .ref 本身可能只存在于旧根，
    /// 只在当前根的目录树里找 .ref 会永远找不到 → 引用链断开（实测就是这条导致 FileNotFound）。</summary>
    private readonly Dictionary<string, string> _explicitRef = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>登记某个 archiveId 的实际文件路径（存在才登记；不存在则忽略）。</summary>
    public void RegisterExplicitPath(string archiveId, string? contentPath, string? manifestPath = null)
    {
        if (string.IsNullOrWhiteSpace(archiveId)) return;
        // 注意（2026-09-23 实测教训，两次踩坑后的最终规则）：
        //  · 去重条目的 archive_item.storage_path 指向 **.ref 引用文件**，不是内容本身：
        //    直接当内容登记 → 校验哈希算的是 26 字节 .ref 的哈希 → 稳定报 HashMismatch；
        //  · 但只登记 canonical 路径也不够：.ref 文件本身可能只存在于旧根，
        //    而解析器只在"当前根的目录树"里找 .ref → 引用链根本走不到 canonical → 还是 FileNotFound。
        // 所以：.ref 单独登记为"引用入口"，解析时先查它、读出 canonical 再继续解析。
        if (!string.IsNullOrWhiteSpace(contentPath))
        {
            if (contentPath!.EndsWith(".ref", StringComparison.OrdinalIgnoreCase))
            {
                if (File.Exists(contentPath)) _explicitRef[archiveId] = contentPath!;
            }
            else if (File.Exists(contentPath)) _explicitContent[archiveId] = contentPath!;
        }
        if (!string.IsNullOrWhiteSpace(manifestPath) && File.Exists(manifestPath)) _explicitManifest[archiveId] = manifestPath!;
    }

    public LocalArchiveStorage(string rootPath, IEnumerable<string>? fallbackRoots = null)
    {
        _root = rootPath ?? throw new ArgumentNullException(nameof(rootPath));
        Directory.CreateDirectory(_root);
        var roots = new List<string> { _root };
        foreach (var r in fallbackRoots ?? Enumerable.Empty<string>())
        {
            var v = r?.Trim();
            if (string.IsNullOrWhiteSpace(v)) continue;
            if (!roots.Contains(v, StringComparer.OrdinalIgnoreCase)) roots.Add(v);
        }
        _readRoots = roots.ToArray();
    }

    public string GetStoragePath(string archiveId)
    {
        if (_explicitContent.TryGetValue(archiveId, out var hint)) return hint;
        if (_explicitRef.TryGetValue(archiveId, out var refHint)) return refHint;   // 引用入口（旧根里的 .ref）
        foreach (var root in _readRoots)
        {
            var reference = RefPath(root, archiveId);
            if (File.Exists(reference)) return reference;
            var preferred = PreferredStoragePath(root, archiveId);
            if (File.Exists(preferred)) return preferred;
            var legacy = LegacyStoragePath(root, archiveId);
            if (File.Exists(legacy)) return legacy;
        }
        return PreferredStoragePath(_root, archiveId);
    }
    public string GetManifestPath(string archiveId)
    {
        if (_explicitManifest.TryGetValue(archiveId, out var hint)) return hint;
        foreach (var root in _readRoots)
        {
            var preferred = PreferredManifestPath(root, archiveId);
            if (File.Exists(preferred)) return preferred;
            var legacy = LegacyManifestPath(root, archiveId);
            if (File.Exists(legacy)) return legacy;
        }
        return PreferredManifestPath(_root, archiveId);
    }
    private string StagingPath(string archiveId) => Path.Combine(ArchiveDir(_root, archiveId), SafeId(archiveId) + ".staging");
    private static string RefPath(string root, string archiveId) => Path.Combine(ArchiveDir(root, archiveId), SafeId(archiveId) + ".ref");
    private static string PreferredStoragePath(string root, string archiveId) => Path.Combine(ArchiveDir(root, archiveId), SafeId(archiveId) + ".bin");
    private static string PreferredManifestPath(string root, string archiveId) => Path.Combine(ArchiveDir(root, archiveId), SafeId(archiveId) + ".json");
    private static string LegacyStoragePath(string root, string archiveId) => Path.Combine(root, SafeId(archiveId) + ".bin");
    private static string LegacyManifestPath(string root, string archiveId) => Path.Combine(root, SafeId(archiveId) + ".json");

    public Task<Stream> OpenStagingWriteAsync(string archiveId, CancellationToken ct = default)
    {
        var path = StagingPath(archiveId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        Stream s = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 1024, useAsync: true);
        return Task.FromResult(s);
    }

    public Task<bool> CommitAsync(string archiveId, CancellationToken ct = default)
    {
        var staging = StagingPath(archiveId);
        if (!File.Exists(staging)) return Task.FromResult(false);

        var final = PreferredStoragePath(_root, archiveId);
        Directory.CreateDirectory(Path.GetDirectoryName(final)!);
        if (File.Exists(final)) File.Delete(final); // 幂等：覆盖旧正式文件
        var reference = RefPath(_root, archiveId);
        if (File.Exists(reference)) File.Delete(reference);
        File.Move(staging, final);
        return Task.FromResult(true);
    }

    public Task<Stream> OpenReadAsync(string archiveId, CancellationToken ct = default)
    {
        Stream s = new FileStream(ResolveContentPath(archiveId), FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, useAsync: true);
        return Task.FromResult(s);
    }

    public async Task WriteManifestAsync(Manifest manifest, CancellationToken ct = default)
    {
        manifest.StoragePath = GetStoragePath(manifest.ArchiveId);
        var path = PreferredManifestPath(_root, manifest.ArchiveId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        manifest.MetadataPath = path;
        using var writer = new StreamWriter(path, append: false);
        await writer.WriteAsync(manifest.ToJson()).ConfigureAwait(false);
    }

    public async Task<Manifest?> ReadManifestAsync(string archiveId, CancellationToken ct = default)
    {
        var path = GetManifestPath(archiveId);
        if (!File.Exists(path)) return null;
        using var reader = new StreamReader(path);
        var json = await reader.ReadToEndAsync().ConfigureAwait(false);
        return Manifest.FromJson(json);
    }

    public Task<bool> ExistsAsync(string archiveId, CancellationToken ct = default)
        => Task.FromResult(TryResolveContentPath(archiveId, out _));

    public Task DeleteAsync(string archiveId, CancellationToken ct = default)
    {
        // 主根 + 回退根都要删：历史归档可能落在旧根目录里，只删主根会留孤儿（占空间且看不出）。
        foreach (var root in _readRoots)
        {
            foreach (var p in new[] { PreferredStoragePath(root, archiveId), LegacyStoragePath(root, archiveId), PreferredManifestPath(root, archiveId), LegacyManifestPath(root, archiveId), RefPath(root, archiveId) })
                if (File.Exists(p)) File.Delete(p);
        }
        var staging = StagingPath(archiveId);
        if (File.Exists(staging)) File.Delete(staging);
        return Task.CompletedTask;
    }

    public Task<bool> ReferenceContentAsync(string archiveId, string canonicalArchiveId, CancellationToken ct = default)
    {
        if (string.Equals(archiveId, canonicalArchiveId, StringComparison.OrdinalIgnoreCase))
            return Task.FromResult(true);
        if (!TryResolveContentPath(canonicalArchiveId, out _))
            return Task.FromResult(false);

        foreach (var p in new[] { PreferredStoragePath(_root, archiveId), LegacyStoragePath(_root, archiveId), StagingPath(archiveId) })
            if (File.Exists(p)) File.Delete(p);

        var reference = RefPath(_root, archiveId);
        Directory.CreateDirectory(Path.GetDirectoryName(reference)!);
        File.WriteAllText(reference, canonicalArchiveId, Encoding.UTF8);
        return Task.FromResult(true);
    }

    public Task<bool> IsAvailableAsync(CancellationToken ct = default)
    {
        try
        {
            var probe = Path.Combine(_root, ".probe");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return Task.FromResult(true);
        }
        catch
        {
            return Task.FromResult(false);
        }
    }

    private static string ArchiveDir(string root, string archiveId)
    {
        var bucket = BucketOf(archiveId);
        return Path.Combine(root, bucket.Substring(0, 2), bucket.Substring(2, 2));
    }

    private string ResolveContentPath(string archiveId)
    {
        if (TryResolveContentPath(archiveId, out var path)) return path;
        throw new FileNotFoundException("Archive content not found", archiveId);
    }

    private bool TryResolveContentPath(string archiveId, out string path)
    {
        return TryResolveContentPath(archiveId, new HashSet<string>(StringComparer.OrdinalIgnoreCase), out path);
    }

    private bool TryResolveContentPath(string archiveId, HashSet<string> seen, out string path)
    {
        if (!seen.Add(archiveId)) throw new InvalidDataException("Archive content reference cycle: " + archiveId);

        // 1) 中心下发的记录路径优先（换存储根后仍能读到老内容；见字段注释）
        if (_explicitContent.TryGetValue(archiveId, out var explicitPath)) { path = explicitPath; return true; }

        // 1b) 下发的 .ref 入口（旧根里的引用文件）：读出来继续解析 canonical
        if (_explicitRef.TryGetValue(archiveId, out var explicitRefPath))
        {
            var canonicalId = File.ReadAllText(explicitRefPath, Encoding.UTF8).Trim();
            if (!string.IsNullOrEmpty(canonicalId) && TryResolveContentPath(canonicalId, seen, out path)) return true;
        }

        foreach (var root in _readRoots)
        {
            var preferred = PreferredStoragePath(root, archiveId);
            if (File.Exists(preferred)) { path = preferred; return true; }
            var legacy = LegacyStoragePath(root, archiveId);
            if (File.Exists(legacy)) { path = legacy; return true; }
        }

        foreach (var root in _readRoots)
        {
            var reference = RefPath(root, archiveId);
            if (File.Exists(reference))
            {
                var canonical = File.ReadAllText(reference, Encoding.UTF8).Trim();
                if (!string.IsNullOrEmpty(canonical) && TryResolveContentPath(canonical, seen, out path))
                    return true;
            }
        }

        path = string.Empty;
        return false;
    }

    private static string BucketOf(string archiveId)
    {
        using var sha = SHA256.Create();
        var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(archiveId ?? string.Empty));
        return BitConverter.ToString(hash, 0, 4).Replace("-", string.Empty).ToLowerInvariant();
    }

    private static string SafeId(string archiveId)
    {
        var safe = archiveId ?? string.Empty;
        foreach (var c in Path.GetInvalidFileNameChars())
            safe = safe.Replace(c, '_');
        return safe;
    }
}
