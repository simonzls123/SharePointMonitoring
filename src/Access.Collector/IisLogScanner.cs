using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Archive.Core.Access;

namespace Access.Collector
{
    public sealed class IisLogScanResult
    {
        public List<DocAccessSummary> Documents { get; } = new List<DocAccessSummary>();
        /// <summary>用户级访问热度（用户+文档+天），用于中心 sp_view_access（"访问热度·活跃用户"）。</summary>
        public List<DocUserAccessSummary> UserAccess { get; } = new List<DocUserAccessSummary>();
        public DateTime? EarliestUtc { get; set; }
        public DateTime? LatestUtc { get; set; }
        public long Lines { get; set; }
        public long Accepted { get; set; }
        public long SkippedNoise { get; set; }
        public long SkippedOtherSite { get; set; }
        public long SkippedNotDocument { get; set; }
        public long Unparsed { get; set; }
        public long Bytes { get; set; }
        /// <summary>是否检测到日志轮转/清空（该文件已从头重读）。</summary>
        public bool RotationDetected { get; set; }
    }

    /// <summary>
    /// IIS 日志扫描（PRD v3 R3）：按站点归属过滤后聚合出文档级访问热度。
    /// 采用"每轮整体重算"而不是增量累加——IIS 日志体量小（实测 118MB / 54 万行 ≈ 18 秒），
    /// 重算可避免"计数累加被重复采集放大"，也天然幂等（中心侧 upsert 取较大值）。
    /// </summary>
    public static class IisLogScanner
    {
        /// <summary>
        /// 扫描（支持增量）：传入 cursor 只读各文件新增字节；传入 seed 时在**历史累计状态**上叠加，
        /// 推送的始终是累计值（与中心"取较大值"合并一致）。
        /// </summary>
        public static IisLogScanResult Scan(string siteUrl, IEnumerable<string> logDirectories, string pattern,
            DateTime nowUtc, int maxLines = 0, IisScanCursor? cursor = null, IEnumerable<DocAccessSummary>? seed = null)
        {
            var result = new IisLogScanResult();
            var aggregator = new DocAccessAggregator(nowUtc, siteUrl, "IIS", seed);
            var files = new List<FileInfo>();
            foreach (var dir in logDirectories ?? Enumerable.Empty<string>())
            {
                if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) continue;
                files.AddRange(new DirectoryInfo(dir).GetFiles(string.IsNullOrWhiteSpace(pattern) ? "*.log" : pattern,
                    SearchOption.TopDirectoryOnly));
            }
            files.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));

            foreach (var f in files)
            {
                result.Bytes += f.Length;
                // 增量批次不含文件头的 #Fields 行 → 必须先从文件开头单独取一次，
                // 否则整批都被当作"头解析前的行"跳过（现场：接受=0 但看着在跑）。
                string[]? fields = IisLogIncrementalReader.TryReadHeader(f.FullName);
                try
                {
                    var offset = cursor?.OffsetFor(f.FullName) ?? 0;
                    var remaining = maxLines > 0 ? Math.Max(1, maxLines - (int)result.Lines) : 0;
                    var batch = IisLogIncrementalReader.ReadBatch(f.FullName, offset, remaining);
                    result.RotationDetected |= batch.RotationDetected;
                    cursor?.Update(f.FullName, batch.NewOffset, batch.FileLength, f.LastWriteTimeUtc);
                    foreach (var line in batch.Lines)
                    {
                        if (maxLines > 0 && result.Lines >= maxLines) break;
                        result.Lines++;
                        if (fields == null)
                        {
                            if (IisAccessLogParser.TryParseHeader(line, out var h)) { fields = h; continue; }
                            result.Unparsed++;   // 头未知（异常文件）：计入未解析，绝不静默吞掉
                            continue;
                        }
                        if (!IisAccessLogParser.TryParseLine(line, fields, out var ev) || ev == null) { result.Unparsed++; continue; }
                        aggregator.Add(ev);
                        if (result.EarliestUtc == null || ev.OccurredUtc < result.EarliestUtc) result.EarliestUtc = ev.OccurredUtc;
                        if (result.LatestUtc == null || ev.OccurredUtc > result.LatestUtc) result.LatestUtc = ev.OccurredUtc;
                    }
                }
                catch (IOException) { /* 日志正在轮转：跳过该文件，下轮重算 */ }
            }

            result.Documents.AddRange(aggregator.Build());
            result.UserAccess.AddRange(aggregator.BuildUserAccess());
            result.Accepted = aggregator.Accepted;
            result.SkippedNoise = aggregator.SkippedNoise;
            result.SkippedOtherSite = aggregator.SkippedOtherSite;
            result.SkippedNotDocument = aggregator.SkippedNotDocument;
            return result;
        }

        /// <summary>
        /// **单次遍历、多站点归属**（推荐用法）：一个共享游标只把日志文件读一遍，
        /// 每行依次交给各站点聚合器，**第一个能接收该行的站点**接管它。
        ///
        /// 修复的现场缺陷（2026-09-22）：原实现是"按站点循环 + 共用同一个游标"，
        /// 第一个站点读完整份日志后游标已经到 EOF，其余站点新增行恒为 0 ——
        /// 实测 ArchTest01 收到 362 条、同一份日志里的 ArchTest02 收到 **0 条**（静默漏采）。
        ///
        /// 归属顺序按站点路径**从长到短**排序，保证 /sites/A 比 /sites 更具体、先匹配，
        /// 避免把子站点算到父站点/根站点上。
        /// </summary>
        public static Dictionary<string, IisLogScanResult> ScanMultiSite(
            IEnumerable<string> siteUrls, IEnumerable<string> logDirectories, string pattern,
            DateTime nowUtc, int maxLines = 0, IisScanCursor? cursor = null,
            Func<string, IEnumerable<DocAccessSummary>?>? seedFor = null,
            Func<string, IEnumerable<DocUserAccessSummary>?>? userSeedFor = null)
        {
            var results = new Dictionary<string, IisLogScanResult>(StringComparer.OrdinalIgnoreCase);
            var ordered = (siteUrls ?? Enumerable.Empty<string>())
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => s.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(s => s.Length)          // 路径越长越具体，先匹配
                .ToList();
            var aggregators = new List<KeyValuePair<string, DocAccessAggregator>>();
            foreach (var s in ordered)
            {
                var agg = new DocAccessAggregator(nowUtc, s, "IIS", seedFor?.Invoke(s));
                agg.SeedUserAccess(userSeedFor?.Invoke(s));
                aggregators.Add(new KeyValuePair<string, DocAccessAggregator>(s, agg));
                results[s] = new IisLogScanResult();
            }
            if (aggregators.Count == 0) return results;

            var files = new List<FileInfo>();
            foreach (var dir in logDirectories ?? Enumerable.Empty<string>())
            {
                if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) continue;
                files.AddRange(new DirectoryInfo(dir).GetFiles(string.IsNullOrWhiteSpace(pattern) ? "*.log" : pattern,
                    SearchOption.TopDirectoryOnly));
            }
            files.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));

            long lines = 0;
            bool rotation = false;
            foreach (var f in files)
            {
                foreach (var kv in aggregators) results[kv.Key].Bytes += f.Length;
                // 同上：增量读取必须先单独解析文件头，否则整批静默丢弃。
                string[]? fields = IisLogIncrementalReader.TryReadHeader(f.FullName);
                try
                {
                    var offset = cursor?.OffsetFor(f.FullName) ?? 0;
                    var remaining = maxLines > 0 ? Math.Max(1, maxLines - (int)lines) : 0;
                    var batch = IisLogIncrementalReader.ReadBatch(f.FullName, offset, remaining);
                    rotation |= batch.RotationDetected;
                    cursor?.Update(f.FullName, batch.NewOffset, batch.FileLength, f.LastWriteTimeUtc);
                    foreach (var line in batch.Lines)
                    {
                        if (maxLines > 0 && lines >= maxLines) break;
                        lines++;
                        if (fields == null)
                        {
                            if (IisAccessLogParser.TryParseHeader(line, out var h)) { fields = h; }
                            else { foreach (var kv in aggregators) results[kv.Key].Unparsed++; }
                            continue;
                        }
                        if (!IisAccessLogParser.TryParseLine(line, fields, out var ev) || ev == null)
                        {
                            foreach (var kv in aggregators) results[kv.Key].Unparsed++;
                            continue;
                        }
                        foreach (var kv in aggregators)
                        {
                            var before = kv.Value.Accepted;
                            kv.Value.Add(ev);
                            if (kv.Value.Accepted > before) break;   // 该行已归属此站点
                        }
                    }
                }
                catch (IOException) { /* 日志正在轮转：跳过该文件，下轮重算 */ }
            }

            foreach (var kv in aggregators)
            {
                var r = results[kv.Key];
                r.Lines = lines;
                r.RotationDetected = rotation;
                r.Documents.AddRange(kv.Value.Build());
                r.UserAccess.AddRange(kv.Value.BuildUserAccess());
                r.Accepted = kv.Value.Accepted;
                r.SkippedNoise = kv.Value.SkippedNoise;
                r.SkippedOtherSite = kv.Value.SkippedOtherSite;
                r.SkippedNotDocument = kv.Value.SkippedNotDocument;
            }
            return results;
        }
    }
}
