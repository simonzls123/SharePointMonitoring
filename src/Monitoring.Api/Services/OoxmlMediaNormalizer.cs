using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Monitoring.Api.Services;

/// <summary>
/// 写回前的 OOXML 归一化：**清掉"包内存在、但没有任何部件引用、且与某个被引用件字节完全相同"的媒体副本**。
///
/// 背景（2026-09-23 真机浏览器 E2E）：预览编辑器保存出来的 docx 会把原包媒体再存一份——
/// 实测 功能介绍.docx 编辑前后：36 部件/17 张图（0 重复）→ **79 部件/35 条媒体（17 组内容完全相同）**，
/// 体积 5,045,500B → 10,034,253B（1.99x）；而且被撑大的文件连编辑器自己都打不开（180s 内拿不到可编辑区）。
///
/// 判定为什么是安全的：
///   ① 解析包内**所有** .rels（含 word/_rels、header/footer、chart 各自的 rels）建立 "部件 → 关系 → 目标" 映射；
///   ② 扫描包内**所有** .xml 部件里对关系的引用（r:embed / r:link / r:id，覆盖图片、图表、VML imagedata 等）；
///   ③ 只有"未被任何部件引用"**且**"与某个被引用件字节完全相同"的 media 项才删（保守：唯一内容即使没人引用也不动）；
///   ④ 删完**重新自检**：任何被引用的目标缺失就整体放弃（返回原始字节），绝不产生"引用悬空"的坏包。
/// </summary>
public static class OoxmlMediaNormalizer
{
    private static readonly Regex RelEntry = new(
        "<Relationship\\b[^>]*?\\bId\\s*=\\s*\"(?<id>[^\"]+)\"[^>]*?\\bTarget\\s*=\\s*\"(?<target>[^\"]+)\"[^>]*?/?>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex RelEntryAlt = new(
        "<Relationship\\b[^>]*?\\bTarget\\s*=\\s*\"(?<target>[^\"]+)\"[^>]*?\\bId\\s*=\\s*\"(?<id>[^\"]+)\"[^>]*?/?>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex RelRef = new(
        "r:(?:embed|link|id)\\s*=\\s*\"(?<id>[^\"]+)\"",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private const long MaxBytes = 300L * 1024 * 1024;   // 超大可先不动（避免大包一次性读两遍内存）

    public sealed record Result(byte[] Content, int RemovedEntries, long SavedBytes, string? Note)
    {
        public bool Changed => RemovedEntries > 0;
    }

    /// <summary>归一化写回内容。任何异常都退化为"原样返回"，绝不因为归一化失败而丢内容。</summary>
    public static Result Normalize(byte[] content)
    {
        if (content.Length < 512 || content.Length > MaxBytes) return new Result(content, 0, 0, null);
        if (content[0] != 0x50 || content[1] != 0x4B) return new Result(content, 0, 0, null);   // 不是 zip

        try
        {
            var parts = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            using (var input = new MemoryStream(content, writable: false))
            using (var zip = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: false))
            {
                foreach (var e in zip.Entries)
                {
                    using var s = e.Open();
                    using var ms = new MemoryStream();
                    s.CopyTo(ms);
                    parts[e.FullName] = ms.ToArray();
                }
            }
            if (!parts.ContainsKey("[Content_Types].xml")) return new Result(content, 0, 0, null);  // 不是 OOXML

            var targets = ResolveTargets(parts);                       // 被引用的包内路径（小写集合）
            if (targets.Count == 0) return new Result(content, 0, 0, null);

            // 被引用 media 的哈希 → 保留；未被引用且哈希命中的 media → 删
            var referencedHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var t in targets)
                if (IsMedia(t) && parts.TryGetValue(t, out var b)) referencedHashes.Add(Hash(b));
            if (referencedHashes.Count == 0) return new Result(content, 0, 0, null);

            var toRemove = new List<string>();
            long saved = 0;
            foreach (var kv in parts)
            {
                var name = kv.Key;
                if (!IsMedia(name)) continue;
                var lower = name.ToLowerInvariant();
                if (targets.Contains(lower)) continue;                  // 被引用 → 不动
                if (!referencedHashes.Contains(Hash(kv.Value))) continue; // 内容唯一 → 不动（保守）
                toRemove.Add(name);
                saved += kv.Value.Length;
            }
            if (toRemove.Count == 0) return new Result(content, 0, 0, null);

            // rels 里指向被删项的 <Relationship> 一并摘掉，避免留下悬空关系
            var removedLower = new HashSet<string>(toRemove.Select(x => x.ToLowerInvariant()), StringComparer.OrdinalIgnoreCase);
            foreach (var relsName in parts.Keys.Where(k => k.EndsWith(".rels", StringComparison.OrdinalIgnoreCase)).ToList())
            {
                var text = Encoding.UTF8.GetString(parts[relsName]);
                var rewritten = RemoveRelEntries(relsName, text, removedLower);
                if (!ReferenceEquals(rewritten, text)) parts[relsName] = Encoding.UTF8.GetBytes(rewritten);
            }
            foreach (var name in toRemove) parts.Remove(name);

            // 自检：重新解析引用，确认没有"被引用但不存在"的目标
            var afterTargets = ResolveTargets(parts);
            foreach (var t in afterTargets)
                if (!parts.ContainsKey(t)) return new Result(content, 0, 0, "自检失败：归一化后出现悬空引用，已放弃改写");

            var output = new MemoryStream();
            using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (var kv in parts)
                {
                    var entry = zip.CreateEntry(kv.Key, CompressionLevel.Optimal);
                    using var s = entry.Open();
                    s.Write(kv.Value, 0, kv.Value.Length);
                }
            }
            var bytes = output.ToArray();
            if (bytes.Length >= content.Length) return new Result(content, 0, 0, "归一化后反而更大，已放弃改写");
            return new Result(bytes, toRemove.Count, content.Length - bytes.Length,
                $"移除 {toRemove.Count} 个未被引用且内容重复的媒体，节省 {(content.Length - bytes.Length) / 1024:n0} KB");
        }
        catch (Exception ex)
        {
            return new Result(content, 0, 0, "归一化异常（已保留原始内容）：" + ex.Message);
        }
    }

    private static bool IsMedia(string path)
    {
        var p = path.ToLowerInvariant();
        return p.Contains("/media/") || p.StartsWith("media/");
    }

    private static string Hash(byte[] b) => Convert.ToHexString(SHA256.HashData(b));

    /// <summary>解析包内所有部件引用到的包内路径（相对包根、小写）。</summary>
    private static HashSet<string> ResolveTargets(Dictionary<string, byte[]> parts)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in parts)
        {
            if (!kv.Key.EndsWith(".rels", StringComparison.OrdinalIgnoreCase)) continue;
            var relsPath = kv.Key;
            var baseDir = BaseDirOfRels(relsPath);
            var relsText = Encoding.UTF8.GetString(kv.Value);
            var idToTarget = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (Match m in RelEntry.Matches(relsText))
                idToTarget[m.Groups["id"].Value] = m.Groups["target"].Value;
            foreach (Match m in RelEntryAlt.Matches(relsText))
                idToTarget[m.Groups["id"].Value] = m.Groups["target"].Value;
            if (idToTarget.Count == 0) continue;

            var ownerPath = OwnerOfRels(relsPath);
            if (ownerPath is null) continue;
            if (!parts.TryGetValue(ownerPath, out var ownerBytes)) continue;
            var ownerText = Encoding.UTF8.GetString(ownerBytes);
            foreach (Match m in RelRef.Matches(ownerText))
            {
                if (!idToTarget.TryGetValue(m.Groups["id"].Value, out var target)) continue;
                var resolved = ResolveRelative(baseDir, target);
                if (resolved is not null) result.Add(resolved);
            }
        }
        return result;
    }

    private static string? OwnerOfRels(string relsPath)
    {
        var idx = relsPath.LastIndexOf("/_rels/", StringComparison.OrdinalIgnoreCase);
        if (idx >= 0)
        {
            var dir = relsPath[..idx];
            var leaf = relsPath[(idx + "/_rels/".Length)..];
            if (leaf.EndsWith(".rels", StringComparison.OrdinalIgnoreCase)) leaf = leaf[..^5];
            return dir.Length == 0 ? leaf : dir + "/" + leaf;
        }
        return relsPath.Equals("_rels/.rels", StringComparison.OrdinalIgnoreCase) ? "[Content_Types].xml" : null;
    }

    private static string BaseDirOfRels(string relsPath)
    {
        var idx = relsPath.LastIndexOf("/_rels/", StringComparison.OrdinalIgnoreCase);
        return idx >= 0 ? relsPath[..idx] : string.Empty;
    }

    private static string? ResolveRelative(string baseDir, string target)
    {
        if (target.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            target.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            target.StartsWith("file:", StringComparison.OrdinalIgnoreCase)) return null;
        var t = target.Replace('\\', '/').TrimStart('/');
        if (t.StartsWith("../", StringComparison.Ordinal) || t.StartsWith("./", StringComparison.Ordinal))
        {
            var combined = baseDir.Length == 0 ? t : baseDir + "/" + t;
            var segs = new List<string>();
            foreach (var s in combined.Split('/'))
            {
                if (s == "." || s.Length == 0) continue;
                if (s == "..") { if (segs.Count > 0) segs.RemoveAt(segs.Count - 1); continue; }
                segs.Add(s);
            }
            return string.Join('/', segs).ToLowerInvariant();
        }
        var full = baseDir.Length == 0 ? t : baseDir + "/" + t;
        return full.ToLowerInvariant();
    }

    /// <summary>删掉 rels 里指向被移除目标的 <Relationship> 节点。</summary>
    private static string RemoveRelEntries(string relsPath, string relsText, HashSet<string> removedLower)
    {
        var baseDir = BaseDirOfRels(relsPath);
        var changed = false;
        var rewritten = RelEntry.Replace(relsText, m =>
        {
            var resolved = ResolveRelative(baseDir, m.Groups["target"].Value);
            if (resolved is not null && removedLower.Contains(resolved)) { changed = true; return string.Empty; }
            return m.Value;
        });
        if (!changed)
            rewritten = RelEntryAlt.Replace(relsText, m =>
            {
                var resolved = ResolveRelative(baseDir, m.Groups["target"].Value);
                if (resolved is not null && removedLower.Contains(resolved)) { changed = true; return string.Empty; }
                return m.Value;
            });
        return changed ? rewritten : relsText;
    }
}
