using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.ServiceProcess;
using System.Threading;
using System.Threading.Tasks;
using Archive.Core.Access;

namespace Access.Collector
{
    /// <summary>
    /// 独立访问采集服务（PRD v3 R3）：周期性采集 IIS 日志（可选 SPAudit）并推送中心。
    /// 与归档/监控组件完全解耦——只读日志、只写中心的访问汇总表。
    /// </summary>
    public sealed class AccessCollectorService : ServiceBase
    {
        private readonly CollectorOptions _options;
        private CancellationTokenSource? _cts;
        private Task? _loop;
        private DateTime _lastInventoryUtc = DateTime.MinValue;
        private DateTime _lastPlatformHealthUtc = DateTime.MinValue;

        public AccessCollectorService(CollectorOptions options) { _options = options; ServiceName = "AccessCollector"; }

        protected override void OnStart(string[] args) => Start();
        protected override void OnStop() => StopLoop();

        public void Start()
        {
            _cts = new CancellationTokenSource();
            _loop = Task.Run(() => RunAsync(_cts.Token));
        }

        private void StopLoop()
        {
            try { _cts?.Cancel(); _loop?.Wait(TimeSpan.FromSeconds(30)); } catch { }
        }

        public static void Log(string message)
        {
            var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}";
            Console.WriteLine(line);
            try
            {
                var path = CollectorOptions.Load(AppDomain.CurrentDomain.BaseDirectory + "accesscollector.config.json").LogFile;
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir!);
                File.AppendAllText(path, line + Environment.NewLine, new System.Text.UTF8Encoding(false));
            }
            catch { }
        }

        public async Task RunAsync(CancellationToken ct)
        {
            Log($"Access.Collector 启动：CollectorId={_options.CollectorId}，站点={_options.SiteUrls.Length}，日志目录={string.Join(" ; ", _options.IisLogDirectories)}，间隔={_options.IntervalSeconds}s");
            if (_options.Token == CollectorOptions.DemoToken)
                Log("警告：当前使用演示 Token，生产必须在 accesscollector.config.json 配置专属 Token");

            using (var center = new CenterAccessClient(_options, Log))
            {
                var heartbeatSeconds = Math.Max(30, Math.Min(240, _options.HeartbeatIntervalSeconds));
                var heartbeatEvery = TimeSpan.FromSeconds(heartbeatSeconds);
                var cycleEvery = TimeSpan.FromSeconds(Math.Max(60, _options.IntervalSeconds));
                var nextCycleUtc = DateTime.MinValue;
                while (!ct.IsCancellationRequested)
                {
                    await center.PushHeartbeatAsync(ct).ConfigureAwait(false);
                    if (DateTime.UtcNow >= nextCycleUtc)
                    {
                        await RunCycleAsync(center, ct).ConfigureAwait(false);
                        nextCycleUtc = DateTime.UtcNow + cycleEvery;
                    }
                    try { await Task.Delay(heartbeatEvery, ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                }
            }
        }

        private Dictionary<string, DateTime> LoadAuditCursors()
        {
            try
            {
                if (File.Exists(_options.AuditCursorFile))
                {
                    var json = File.ReadAllText(_options.AuditCursorFile);
                    var map = JsonSerializer.Deserialize<Dictionary<string, DateTime>>(json);
                    if (map != null) return new Dictionary<string, DateTime>(map, StringComparer.OrdinalIgnoreCase);
                }
            }
            catch { }
            return new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        }

        private void SaveAuditCursors(Dictionary<string, DateTime> cursors)
        {
            try
            {
                var dir = Path.GetDirectoryName(_options.AuditCursorFile);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir!);
                File.WriteAllText(_options.AuditCursorFile, JsonSerializer.Serialize(cursors,
                    new JsonSerializerOptions { WriteIndented = true }));
            }
            catch { }
        }

        /// <summary>单轮采集（--once 验收模式复用同一实现）。</summary>
        public async Task RunCycleAsync(CenterAccessClient center, CancellationToken ct)
        {
            var cursor = IisScanCursor.Load(_options.IisCursorFile);
            var state = DocAccessStateStore.Load(_options.StateFile);
            var auditCursor = LoadAuditCursors();

            // —— 农场盘点源（容量风险数据生产者）：与访问采集同进程、按自己的间隔节流 ——
            // 现场缺口（2026-09-22）：web_application / content_database / site_collection /
            // site_daily_snapshot 只有 DbSeeder 种子，容量页与容量预警全是假数据。
            if (_options.EnableInventorySource)
            {
                var interval = TimeSpan.FromSeconds(Math.Max(60, _options.InventoryIntervalSeconds));
                if (DateTime.UtcNow - _lastInventoryUtc >= interval)
                {
                    try
                    {
                        var payload = FarmInventoryCollector.Collect(_options, Log,
                            _options.InventoryWebApplicationUrls, _options.InventorySiteUrls);
                        var ok = await center.PushInventoryAsync(payload, ct).ConfigureAwait(false);
                        if (ok) _lastInventoryUtc = DateTime.UtcNow;   // 失败下轮重试
                    }
                    catch (Exception ex) { Log("盘点失败：" + ex.Message); }
                }
            }

            // —— OM 平台健康源：Health Analyzer / Timer Job / Search / Cache / WFE ——
            if (_options.EnablePlatformHealthSource)
            {
                var interval = TimeSpan.FromSeconds(Math.Max(60, _options.PlatformHealthIntervalSeconds));
                if (DateTime.UtcNow - _lastPlatformHealthUtc >= interval)
                {
                    try
                    {
                        var health = PlatformHealthCollector.Collect(_options, Log);
                        var ok = await center.PushPlatformHealthAsync(health, ct).ConfigureAwait(false);
                        if (ok) _lastPlatformHealthUtc = DateTime.UtcNow;
                    }
                    catch (Exception ex) { Log("平台健康采集失败：" + ex.Message); }
                }
            }

            // —— IIS 源：**单次遍历、多站点归属**（共享游标只读一遍日志）——
            // 修复现场缺陷（2026-09-22）：原实现按站点循环、共用同一游标，第一个站点读完后游标到 EOF，
            // 其余站点新增行恒为 0（实测 ArchTest01=362 条 / ArchTest02=0 条，静默漏采）。
            if (_options.EnableIisSource)
            {
                var scanNow = DateTime.UtcNow;
                var scans = IisLogScanner.ScanMultiSite(_options.SiteUrls, _options.IisLogDirectories, _options.IisLogPattern,
                    scanNow, _options.MaxLinesPerRun, cursor, site => state.ForSite(site),
                    site => state.UserAccessForSite(site));
                foreach (var site in (_options.SiteUrls ?? Array.Empty<string>()))
                {
                    if (ct.IsCancellationRequested) break;
                    if (string.IsNullOrWhiteSpace(site) || !scans.TryGetValue(site.Trim(), out var scan)) continue;
                    try
                    {
                        var ok = await center.PushAsync(site, scan.Documents, scan.LatestUtc ?? scanNow,
                            state.FirstCollectedUtc.TryGetValue(site, out var first) ? first : scan.EarliestUtc,
                            null, _options.PushBatchSize, "IIS", ct).ConfigureAwait(false);
                        if (ok)
                        {
                            state.UpdateSite(site, scan.Documents, scanNow);
                            state.UpdateSiteUserAccess(site, scan.UserAccess, scanNow);
                            state.Save(_options.StateFile);
                        }
                        Log($"站点 {site}（IIS）：新增行={scan.Lines} 接受={scan.Accepted} 噪声={scan.SkippedNoise} 他站={scan.SkippedOtherSite} 非文档={scan.SkippedNotDocument} 轮转={scan.RotationDetected} → 累计文档={scan.Documents.Count}，推送={(ok ? "成功" : "失败")}");

                        // 用户级访问热度（谁看了哪个文档）→ 中心 sp_view_access。
                        // 只推本轮新增；失败下轮重传（游标在发布中心侧按"推送成功"才推进）。
                        if (ok && scan.UserAccess.Count > 0)
                        {
                            var viewOk = await center.PushViewAccessAsync(site, scan.UserAccess, _options.PushBatchSize, ct)
                                .ConfigureAwait(false);
                            if (!viewOk) Log($"站点 {site}：用户级访问热度上报失败（{scan.UserAccess.Count} 组），下轮重试");
                        }
                    }
                    catch (Exception ex)
                    {
                        Log($"站点 {site}（IIS）采集失败：{ex.Message}");
                        try { await center.PushAsync(site, Array.Empty<Archive.Core.Access.DocAccessSummary>(), null, null, ex.Message, _options.PushBatchSize, ct).ConfigureAwait(false); } catch { }
                    }
                }
                cursor.Save(_options.IisCursorFile);   // 单次遍历：游标只保存一次
            }

            // —— 审计源（可选）：按站点逐个读 SPAuditQuery（与 IIS 无关，保持原逻辑）——
            foreach (var site in _options.SiteUrls ?? Array.Empty<string>())
            {
                if (ct.IsCancellationRequested) break;
                try
                {
                    var now = DateTime.UtcNow;
                    var seed = state.ForSite(site);
                    if (_options.EnableAuditSource)
                    {
                        var auditSites = (_options.AuditSiteUrls != null && _options.AuditSiteUrls.Length > 0)
                            ? _options.AuditSiteUrls : _options.SiteUrls;
                        if (Array.IndexOf(auditSites, site) >= 0)
                        {
                            var since = auditCursor.TryGetValue(site, out var c) ? c.AddMinutes(-Math.Max(0, _options.AuditLookbackMinutes)) : now.AddDays(-1);
                            var entries = AuditAccessSource.Read(site, since, now, _options.AuditMaxRowsPerSite, Log);
                            var agg = new Archive.Core.Access.AuditAccessAggregator(now, site, seed);
                            foreach (var e in entries) agg.Add(e);
                            var docs = agg.Build();
                            var auditOk = await center.PushAsync(site, docs.ToList(), now, state.FirstCollectedUtc.TryGetValue(site, out var f2) ? f2 : now,
                                null, _options.PushBatchSize, "Audit", ct).ConfigureAwait(false);
                            if (auditOk)
                            {
                                auditCursor[site] = now;
                                SaveAuditCursors(auditCursor);
                                Log($"站点 {site}（审计）：条目={entries.Count} 接受={agg.Accepted} 噪声={agg.SkippedNoise} 非文档={agg.SkippedNotDocument} → 文档={docs.Count}，推送=成功");
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    Log($"站点 {site} 采集失败：{ex.Message}");
                    try { await center.PushAsync(site, Array.Empty<Archive.Core.Access.DocAccessSummary>(), null, null, ex.Message, _options.PushBatchSize, ct).ConfigureAwait(false); } catch { }
                }
            }
        }
    }
}
