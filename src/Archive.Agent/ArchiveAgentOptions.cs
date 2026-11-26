using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Archive.Agent
{
    /// <summary>Archive Agent 配置（设计文档 29.5 / 29.11）。</summary>
    public sealed class ArchiveAgentOptions
    {
        /// <summary>演示默认 Token；生产必须改为管理员单独签发的值。</summary>
        public const string DemoToken = "demo-agent-token";

        public string AgentId { get; set; } = "ARCHIVE-AGENT-01";
        /// <summary>兼容旧版：单网站集绑定。PRD v3 R6 起优先使用 SiteUrls（一机一 Agent 可绑多站点）。</summary>
        public string SiteUrl { get; set; } = "";
        /// <summary>PRD v3 R6：本 Agent（=本服务器）负责的网站集集合；为空时回退 SiteUrl。</summary>
        [JsonConverter(typeof(StringOrArrayConverter))]
        public string[] SiteUrls { get; set; } = Array.Empty<string>();
        /// <summary>PRD v3 R6：物理服务器名，默认取本机机器名（AgentId 可另行加后缀，机器名单独登记）。</summary>
        public string MachineName { get; set; } = Environment.MachineName;
        public string CenterBaseUrl { get; set; } = "http://localhost:5000";
        public string Token { get; set; } = DemoToken;
        public string Version { get; set; } = "1.0.0";

        /// <summary>所属 Farm 标识，写入归档项元数据。</summary>
        public string FarmId { get; set; } = "SP2019-FARM-01";

        public int PollIntervalSeconds { get; set; } = 15;
        public int LeaseSeconds { get; set; } = 300;
        /// <summary>PRD V1.1 R4：agent+worker 心跳上报频率（默认 5s，参考 spmove ≥5s 节流）。</summary>
        public int HeartbeatIntervalSeconds { get; set; } = 5;
        /// <summary>PRD V1.1 R4：worker 心跳租约秒数；中心端按此计算 lease_expires_at，过期判"心跳中断"。</summary>
        public int WorkerLeaseSeconds { get; set; } = 60;
        /// <summary>并发归档/还原槽位数。生产大库可按服务器与存储吞吐设置为 2~4，默认 1 保持旧行为。</summary>
        public int WorkerSlots { get; set; } = 1;
        /// <summary>PRD v3 R6：进程级任务并发上限（0=等于 WorkerSlots）。</summary>
        public int MaxConcurrentJobs { get; set; } = 0;
        /// <summary>PRD v3 R6：执行窗口 HH:mm-HH:mm（空=全天）。</summary>
        public string ExecutionWindow { get; set; } = "";
        /// <summary>PRD v3 R6：单轮归档文件数上限。</summary>
        public int MaxBatchFilesPerRun { get; set; } = 5000;
        /// <summary>PRD v3 R6：单轮归档容量上限（字节）。</summary>
        public long MaxBatchBytesPerRun { get; set; } = 500L * 1024 * 1024 * 1024;
        /// <summary>PRD v3 R6：单轮最长运行时长（分钟）。</summary>
        public int MaxRunMinutes { get; set; } = 480;
        /// <summary>PRD v3 R4：FastScan（内容库直读）配置，M2 使用。</summary>
        public FastScanOptions FastScan { get; set; } = new FastScanOptions();

        /// <summary>
        /// 网站集目录树采集（2026-09-19 新增）：管理中心"选择归档目录"需要**所有网站集的目录树**，
        /// 而 FastScan 只产出"命中目录"。开启后按 IntervalSeconds（默认 6h）采集并上报。
        /// </summary>
        public SiteTreeOptions SiteTree { get; set; } = new SiteTreeOptions();

        // 归档存储根目录【已移除】：不再由 Agent 自带，改由中心「归档与还原 → 编辑存储设置」配置页统一下发
        // （随每次 claim 返回 storageRoot）。这样存储位置只有"一个地方的值"，不会中心一套、Agent 一套。

        /// <summary>无 SOM 时本地模拟 SharePoint 内容库目录。</summary>
        public string SharePointRoot { get; set; } = @"C:\ProgramData\ArchiveAgent\sp-sim";

        /// <summary>限速：每秒最大字节数，0 不限速（设计文档 29.16.2）。</summary>
        public long MaxBytesPerSecond { get; set; } = 0;
        /// <summary>
        /// 归档静态加密密钥（PRD v3 R7）：中心启用加密时必须在本机配置与中心一致的密钥，
        /// 否则 Agent 拒绝写入（避免"中心以为加密、实际明文"）。留空=不加密。
        /// </summary>
        public string? EncryptionKey { get; set; }
        /// <summary>流式拷贝缓冲区大小，默认 1MB。</summary>
        public int BufferSize { get; set; } = 1024 * 1024;
        /// <summary>提交归档文件后是否重新读取归档文件校验 SHA256。默认 true；超大批量窗口可关闭以减少一遍存储读 I/O。</summary>
        public bool VerifyAfterCommit { get; set; } = true;
        /// <summary>归档复制过程中每处理多少字节上报一次进度并续租。0 表示只在开始/结束上报。</summary>
        public long ProgressIntervalBytes { get; set; } = 32L * 1024 * 1024;
        public int MaxRetries { get; set; } = 3;

        /// <summary>
        /// 读取时可回退的归档存储根目录（历史上用过的根）。
        ///
        /// 现场事故（2026-09-22）：中心把存储根从本机路径换成共享 UNC 后，新归档没问题，
        /// 但**归档在旧根目录里的文件**（本机 C:\SharePointMonitoring\Archive）在还原时报
        /// `[FileNotFound] 归档文件或清单不存在`，而且立刻被重领、把重试次数烧光。
        /// 中心侧已支持 Archive:StorageRootFallbacks，Agent 侧也必须能回退，否则老归档永远还原不了。
        /// 注意：这里写的是**本机视角**的路径（每台 Agent 各自的旧根目录）。
        /// </summary>
        [JsonConverter(typeof(StringOrArrayConverter))]
        public string[] StorageRootFallbacks { get; set; } = Array.Empty<string>();

        // —— SharePoint 审计日志采集（用户操作审计）——
        /// <summary>是否启用审计采集（需站点集已开启审计并勾选事件）。</summary>
        public bool EnableAuditCollection { get; set; } = false;
        /// <summary>要采集审计的 Site Collection URL 列表。</summary>
        [JsonConverter(typeof(StringOrArrayConverter))]
        public string[] AuditSiteUrls { get; set; } = Array.Empty<string>();
        /// <summary>审计采集间隔秒。</summary>
        public int AuditIntervalSeconds { get; set; } = 60;
        /// <summary>晚到安全回看分钟数（每轮从上次水位再往前回看，避免边界丢事件）。</summary>
        public int AuditLookbackMinutes { get; set; } = 5;
        /// <summary>单站点单轮最多拉取条数（防一次拉爆）。</summary>
        public int AuditMaxRowsPerSite { get; set; } = 2000;
        /// <summary>审计游标文件路径。</summary>
        public string AuditCursorFile { get; set; } = @"C:\ProgramData\ArchiveAgent\audit-cursors.json";

        public static ArchiveAgentOptions Load(string path, Action<string>? log = null)
        {
            try
            {
                if (File.Exists(path))
                {
                    var json = File.ReadAllText(path);
                    var opt = JsonSerializer.Deserialize<ArchiveAgentOptions>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                    if (opt != null) return opt;
                    log?.Invoke($"配置文件 {path} 内容为空，使用默认配置");
                }
                else
                {
                    log?.Invoke($"未找到配置文件 {path}，使用默认配置");
                }
            }
            catch (Exception ex)
            {
                // 配置损坏时按默认值运行，但必须留痕，避免错误配置静默生效
                log?.Invoke($"配置文件 {path} 解析失败，使用默认配置：{ex.Message}");
            }
            return new ArchiveAgentOptions();
        }

        /// <summary>
        /// 生效的网站集集合：SiteUrls 优先，为空时回退单值 SiteUrl（兼容旧配置）。
        /// 去重、去空白、忽略大小写；并把单个值里用逗号/分号连写的多个 URL 拆开。
        ///
        /// 为什么必须拆：现场实测（2026-09-22）用工具写入配置时，PowerShell 把
        /// `-SiteUrls a,b` 当成一个字符串写进了数组，Agent 于是把 "a,b" 当成一个网站集，
        /// 中心按该 URL 查策略恒为空 → FastScan 日志只有"站点=0 行=0"，**归档静默停摆**，
        /// 表面上服务 Running、心跳 Online，完全看不出问题。这里做一次兜底拆分，
        /// 避免配置写法把整个归档链路悄悄关掉。
        /// </summary>
        public string[] EffectiveSiteUrls()
        {
            var list = new List<string>();
            void Add(string? s)
            {
                if (string.IsNullOrWhiteSpace(s)) return;
                // 一个元素可能是 "url1,url2" / "url1;url2"（工具传参或手工编辑造成）。
                foreach (var piece in s!.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    var v = piece.Trim();
                    if (v.Length == 0) continue;
                    var duplicate = false;
                    foreach (var x in list)
                        if (string.Equals(x, v, StringComparison.OrdinalIgnoreCase)) { duplicate = true; break; }
                    if (!duplicate) list.Add(v);
                }
            }
            foreach (var s in SiteUrls ?? Array.Empty<string>()) Add(s);
            if (list.Count == 0) Add(SiteUrl);
            return list.ToArray();
        }
    }

    /// <summary>
    /// 容忍"该是数组却写成字符串"的配置：Windows PowerShell 5.1 的 ConvertTo-Json 会把
    /// 单元素数组塌成字符串，写进 archiveagent.config.json 后 SiteUrls 变成 "http://a"。
    /// 默认反序列化会抛 JsonException，被 Load() 吞掉后**整份配置回退默认值**
    /// （AgentId/中心地址/token 全丢），现场表现是"服务在跑、心跳在线、什么都不干"。
    /// 这里显式接受两种形态，并把字符串里的逗号/分号一并拆开。
    /// </summary>
    public sealed class StringOrArrayConverter : JsonConverter<string[]>
    {
        public override string[] Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            switch (reader.TokenType)
            {
                case JsonTokenType.Null:
                    return Array.Empty<string>();
                case JsonTokenType.String:
                    return Split(reader.GetString()).ToArray();
                case JsonTokenType.StartArray:
                    var list = new List<string>();
                    while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                    {
                        if (reader.TokenType == JsonTokenType.String) list.AddRange(Split(reader.GetString()));
                        else if (reader.TokenType != JsonTokenType.Null) { reader.Skip(); continue; }
                    }
                    return list.ToArray();
                default:
                    reader.Skip();
                    return Array.Empty<string>();
            }
        }

        private static IEnumerable<string> Split(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) yield break;
            foreach (var piece in value!.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var v = piece.Trim();
                if (v.Length > 0) yield return v;
            }
        }

        public override void Write(Utf8JsonWriter writer, string[] value, JsonSerializerOptions options)
        {
            writer.WriteStartArray();
            foreach (var s in value ?? Array.Empty<string>()) writer.WriteStringValue(s);
            writer.WriteEndArray();
        }
    }

    /// <summary>FastScan（内容库直读快速扫描）配置（PRD v3 R4）。</summary>
    public sealed class FastScanOptions
    {
        public bool Enabled { get; set; } = false;
        /// <summary>扫描间隔秒（默认 1 小时）。</summary>
        public int IntervalSeconds { get; set; } = 3600;
        public int BatchSize { get; set; } = 290;
        public int CommandTimeoutSeconds { get; set; } = 600;
        /// <summary>优先使用 AlwaysOn 只读副本连接。</summary>
        public bool ContentDbReadOnlyReplica { get; set; } = true;
        /// <summary>配置库连接串（留空则读取 Farm 注册表 ConfigDB dsn）。</summary>
        public string? ConfigDbConnectionString { get; set; }
        /// <summary>SQL 账号（留空使用集成认证——生产推荐独立只读账号）。</summary>
        public string? SqlUser { get; set; }
        public string? SqlPassword { get; set; }
        /// <summary>单策略单轮最多候选数（0=不限）。</summary>
        public int MaxCandidatesPerPolicy { get; set; } = 5000;
        /// <summary>单次上报条数。</summary>
        public int UploadBatchSize { get; set; } = 500;
        /// <summary>
        /// 近 N 天修改保护（0=不保护），默认 7：刚改过的文件不参与归档，避免"用户还在编辑就被搬走"。
        /// 从前写死为 7 —— 策略表里没有这一列、界面上也看不到，现场表现为"往策略目录放新文件后候选恒为 0"，
        /// 让人误以为归档坏了。现在可在此显式调整（例如试点目录可设 0 立即归档），
        /// 扫描日志也会回报"近N天修改保护跳过=K"。
        /// </summary>
        public int RecentModifyGuardDays { get; set; } = 7;
        /// <summary>
        /// 扫描分片（PRD v3 多机并行效率）：把"一个网站集的全量 AllDocs 扫描"切成 ShardCount 份，
        /// 每台 Agent 只扫自己那一份（ShardIndex），避免 N 台 Agent 各扫一遍全站（现场实测：
        /// 2 台 Agent 扫 14 万行站点，每轮候选行 = 2 × 6014，SQL 读放大一倍、候选表也翻倍）。
        /// 默认 1 = 不分片（单机/不确定 Agent 台数时保持"人人扫全站"的保守语义）。
        /// **注意**：开分片后必须保证 0..ShardCount-1 每一片都有在线 Agent，否则该片文件永远扫不到。
        /// </summary>
        public int ShardCount { get; set; } = 1;
        /// <summary>本 Agent 负责的分片号（0..ShardCount-1）。</summary>
        public int ShardIndex { get; set; } = 0;
    }
}
