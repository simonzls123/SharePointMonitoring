using System;
using System.IO;
using System.Text.Json;

namespace Access.Collector
{
    /// <summary>独立访问采集组件配置（PRD v3 R3）。</summary>
    public sealed class CollectorOptions
    {
        public const string DemoToken = "demo-agent-token";

        /// <summary>采集组件标识（默认机器名）。</summary>
        public string CollectorId { get; set; } = Environment.MachineName;
        public string CenterBaseUrl { get; set; } = "http://localhost:5000";
        public string Token { get; set; } = DemoToken;

        /// <summary>要采集的网站集（server-relative 路径或完整 URL），逐个站点归属判定。</summary>
        public string[] SiteUrls { get; set; } = Array.Empty<string>();
        /// <summary>IIS 日志目录（可多个，例如各 W3SVC 目录）。</summary>
        public string[] IisLogDirectories { get; set; } = Array.Empty<string>();
        /// <summary>日志文件名通配（默认 u_ex*.log，避免误采其他 IIS 站点的日志）。</summary>
        public string IisLogPattern { get; set; } = "u_ex*.log";

        /// <summary>采集周期（秒，默认 1 小时）。</summary>
        public int IntervalSeconds { get; set; } = 3600;
        /// <summary>服务心跳周期（秒）。中心超过 5 分钟无心跳会显示离线。</summary>
        public int HeartbeatIntervalSeconds { get; set; } = 60;
        /// <summary>每轮最大读取行数（0=不限；防空转）。</summary>
        public int MaxLinesPerRun { get; set; } = 0;
        /// <summary>单次上报条数。</summary>
        public int PushBatchSize { get; set; } = 500;
        /// <summary>是否启用 IIS 源。</summary>
        public bool EnableIisSource { get; set; } = true;
        /// <summary>是否启用 SharePoint 审计源（需要站点集已开启审计，SOM 构建）。</summary>
        public bool EnableAuditSource { get; set; } = false;
        /// <summary>
        /// 是否启用农场盘点源（SOM：Web 应用 / 内容库 / 网站集用量），推送中心
        /// `/api/agents/inventory`。这是容量风险页、容量预警（rule 51/52）、站点风险评分
        /// 的数据生产者（2026-09-22 补齐缺口）。
        /// </summary>
        public bool EnableInventorySource { get; set; } = false;
        /// <summary>盘点间隔（秒，默认 6 小时；盘点走 SOM 枚举，比 IIS 日志重）。</summary>
        public int InventoryIntervalSeconds { get; set; } = 21600;
        /// <summary>
        /// 是否启用 OM 平台健康源（Health Analyzer / Timer Job / Search / Cache / WFE）。
        /// 该源需要 SOM 构建；默认关闭，部署时显式打开。
        /// </summary>
        public bool EnablePlatformHealthSource { get; set; } = false;
        /// <summary>平台健康采集间隔（秒，默认 15 分钟）。</summary>
        public int PlatformHealthIntervalSeconds { get; set; } = 900;
        /// <summary>只盘点这些 Web 应用（留空=全部）。</summary>
        public string[] InventoryWebApplicationUrls { get; set; } = Array.Empty<string>();
        /// <summary>只盘点这些网站集（留空=全部）。</summary>
        public string[] InventorySiteUrls { get; set; } = Array.Empty<string>();
        /// <summary>要采集审计的站点集（留空则用 SiteUrls）。</summary>
        public string[] AuditSiteUrls { get; set; } = Array.Empty<string>();
        /// <summary>IIS 增量游标文件（记录每个日志文件的字节偏移）。</summary>
        public string IisCursorFile { get; set; } = @"C:\ProgramData\AccessCollector\iis-cursors.json";
        /// <summary>访问汇总累计状态文件（增量采集叠加用，保证中心 max-合并语义正确）。</summary>
        public string StateFile { get; set; } = @"C:\ProgramData\AccessCollector\access-state.json";
        /// <summary>单站点单轮审计最大条目数（防一次拉爆）。</summary>
        public int AuditMaxRowsPerSite { get; set; } = 2000;
        /// <summary>审计采集回看分钟数（防边界丢事件）。</summary>
        public int AuditLookbackMinutes { get; set; } = 5;
        /// <summary>审计游标文件。</summary>
        public string AuditCursorFile { get; set; } = @"C:\ProgramData\AccessCollector\audit-cursors.json";
        public string LogFile { get; set; } = @"C:\ProgramData\AccessCollector\access-collector.log";

        public static CollectorOptions Load(string path, Action<string>? log = null)
        {
            try
            {
                if (File.Exists(path))
                {
                    var json = File.ReadAllText(path);
                    var opt = JsonSerializer.Deserialize<CollectorOptions>(json,
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                    if (opt != null) return opt;
                    log?.Invoke($"配置文件 {path} 内容为空，使用默认配置");
                }
                else log?.Invoke($"未找到配置文件 {path}，使用默认配置");
            }
            catch (Exception ex) { log?.Invoke($"配置文件 {path} 解析失败，使用默认配置：{ex.Message}"); }
            return new CollectorOptions();
        }
    }
}
