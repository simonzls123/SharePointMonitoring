namespace Monitoring.Agent.Config;

/// <summary>Agent 配置（设计文档 5 / 8.5.2）。中心地址、Token、采集频率、日志路径、批量大小、spool。</summary>
public sealed class AgentOptions
{
    public Monitoring.Agent.ProcessActivity.ProcessActivityOptions ProcessActivity { get; set; } = new();
    public string AgentId { get; set; } = Environment.MachineName;
    public string ServerName { get; set; } = Environment.MachineName;
    public string ServerRole { get; set; } = "WFE";

    /// <summary>
    /// 可选的预期 server_node 主键。0 表示由中心心跳绑定；非 0 时必须与中心返回值一致，否则 Agent 拒绝采集。
    /// </summary>
    public long ServerId { get; set; }
    public string AgentVersion { get; set; } = "1.0.0";

    /// <summary>中心平台基地址，例如 https://monitor.contoso.local。</summary>
    public string CenterBaseUrl { get; set; } = "http://localhost:5000";

    /// <summary>Agent Token（生产用 DPAPI 加密存储）。</summary>
    public string Token { get; set; } = "demo-agent-token";

    /// <summary>
    /// 数据面传输：SqlStoredProcedure（生产默认，Agent 通过 TVP 存储过程直接批量写 Monitoring DB）
    /// 或 Http（升级过渡/开发回退）。心跳与站点配置始终仍通过 CenterBaseUrl。
    /// </summary>
    public string IngestTransport { get; set; } = "SqlStoredProcedure";

    /// <summary>
    /// Monitoring SQL Server 连接串。生产首选 Windows 集成认证：Integrated Security=True；
    /// 必须 Encrypt=True；TrustServerCertificate 按 SQL Server 证书部署情况填写。
    /// 可用环境变量 Agent__SqlConnectionString 注入，禁止把口令写进 appsettings。
    /// </summary>
    public string? SqlConnectionString { get; set; }

    /// <summary>强制 SQL 加密。TrustServerCertificate=True 时仍允许连接。</summary>
    public bool RequireSecureSqlTransport { get; set; } = true;

    /// <summary>强制 Windows 集成认证，避免 Agent 主机落地 SQL 密码。生产必须保持 true。</summary>
    public bool RequireIntegratedSqlSecurity { get; set; } = true;

    /// <summary>SQL 批量存储过程命令超时秒。</summary>
    public int SqlCommandTimeoutSeconds { get; set; } = 120;

    /// <summary>本地可靠队列已排空时 SQL Writer 的短暂等待毫秒；有积压时无等待连续排空。</summary>
    public int DeliveryIdleDelayMilliseconds { get; set; } = 250;

    /// <summary>
    /// Agent 进程资源硬限制。默认限制整个 Agent Job（含其短生命周期子进程）最多使用
    /// 3 GiB 已提交内存、整机 10% CPU，防止采集/补传异常挤占 SharePoint 业务资源。
    /// </summary>
    public AgentResourceLimitOptions ResourceLimits { get; set; } = new();

    /// <summary>IIS 日志目录。可指到单个站点 W3SVC&lt;id&gt;，或指到父目录 C:\inetpub\logs\LogFiles 配合 IisLogRecursive 采全部站点。</summary>
    public string IisLogDirectory { get; set; } = @"C:\inetpub\logs\LogFiles";

    /// <summary>
    /// 递归子目录采集 IIS 日志。指到父目录(LogFiles)+递归=一次覆盖所有 W3SVC* 站点；
    /// 站点归属本就按 URL 解析(SiteResolver)，混多站点无碍；指到单个 W3SVC 叶子目录时递归无副作用。
    /// 默认 true（避免只采到管理中心而漏掉内容站点）。
    /// </summary>
    public bool IisLogRecursive { get; set; } = true;

    /// <summary>
    /// 首次发现某个 IIS 日志文件且本地尚无游标时，最多回读最近多少天的日志。
    /// 默认 3 天，避免 Agent 首次部署把多年历史日志一次性回灌到中心；超过窗口的旧文件会在文件末尾建立游标，
    /// 之后若该文件继续追加，新增内容仍会被正常采集。已有游标始终优先，不受此配置影响。
    /// 设为 0 表示关闭首次回读窗口限制、从头读取所有发现的日志文件。
    /// </summary>
    public int InitialIisLookbackDays { get; set; } = 3;

    /// <summary>Agent 本地数据根目录（其下自动拆分 state/queue/quarantine）。生产必须使用绝对路径。</summary>
    public string SpoolDirectory { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "SharePointMonitoring", "Agent");

    /// <summary>
    /// spool 批次文件数护栏；0 表示关闭文件数限制，交由动态磁盘剩余空间护栏。
    /// 达到容量时暂停源游标而不是删除旧批次，保证数据不丢失。
    /// </summary>
    public int SpoolMaxFiles { get; set; } = 0;

    /// <summary>
    /// 可选的 spool 固定字节上限；0 表示关闭。生产默认改用 SpoolMinFreeBytes 动态磁盘护栏，
    /// 即可用容量等于 spool 所在卷当前可用空间减去保留空间。
    /// </summary>
    public long SpoolMaxBytes { get; set; }

    /// <summary>spool 所在卷必须保留的最小可用空间，默认 5 GiB；低于该余量时暂停源游标，不删除数据。</summary>
    public long SpoolMinFreeBytes { get; set; } = 5L * 1024 * 1024 * 1024;

    /// <summary>上传 HTTP 超时秒，避免慢中心长期占用线程。</summary>
    public int UploadTimeoutSeconds { get; set; } = 30;

    /// <summary>单批上传最大尝试次数（含首次），失败按退避重试后落 spool。</summary>
    public int UploadMaxAttempts { get; set; } = 3;

    /// <summary>中心瞬时不可用后暂停网络探测的秒数；冷却期间新批次直接可靠落 spool，避免每批重复等待超时。</summary>
    public int UploadOfflineRetrySeconds { get; set; } = 15;

    /// <summary>没有实时日志积压时，每轮最多补传多少个旧批次；循环会立即继续，故不是吞吐上限。</summary>
    public int SpoolRecoveryBatchSize { get; set; } = 32;

    /// <summary>
    /// 单批最大行数（设计文档 7.1.3：1000-5000）。只限制一次内存批次；有积压时循环不等待，
    /// 会立即继续下一批，因此该值不是每轮、每分钟或总吞吐上限。
    /// </summary>
    public int BatchMaxLines { get; set; } = 5000;

    /// <summary>实时日志已追平时的短暂休眠毫秒数；有积压时不休眠、持续排空。</summary>
    public int LogIdleDelayMilliseconds { get; set; } = 1000;

    /// <summary>重新发现 IIS/ULS 新日志文件的间隔秒；积压排空过程复用缓存文件表，避免反复全目录枚举。</summary>
    public int LogDiscoveryIntervalSeconds { get; set; } = 10;

    /// <summary>游标文件最多间隔多少秒写盘；追平时会立即写盘。</summary>
    public int CursorCheckpointIntervalSeconds { get; set; } = 5;

    /// <summary>
    /// 单次 HTTP 上传的最大条数（分片大小）。ULS/事件日志跨多文件聚合后总量可达数万条，
    /// 必须切片上传——否则单批 gzip 解压后破中心 30MB 请求体上限(400)、或 INSERT 超时(500/HttpClient 超时)。
    /// 真实环境(2026-06-14)实测：ULS 单周期 3 万+条整传必失败。默认 500（ULS nvarchar(max) 文本下安全）。
    /// </summary>
    public int UploadChunkSize { get; set; } = 500;

    /// <summary>
    /// 采集哪些 ULS Level（其余丢弃，从源头降量）。
    /// 真实环境(2026-06-14)实测 139 农场 ULS Level 分布：Medium 91.9%（常规详细日志/已丢）、
    /// Monitorable 4.2%（健康类真信号）、High 3.9%（常规 verbosity 噪声）、Unexpected 0.1%（最高严重级）；
    /// Error/Critical 在本农场【不出现】。故默认保留 Unexpected/Critical/Error/Monitorable，
    /// 【去掉 High】（它是 verbosity 轴的常规级别、保留量大头，非错误）。
    /// High 仅在专项排错时临时加回，并应设结束时间。大小写不敏感。
    /// </summary>
    public string[] UlsLevels { get; set; } = new[] { "Unexpected", "Critical", "Error", "Monitorable" };

    /// <summary>性能计数器和 EventLog 的采集间隔秒；IIS/ULS 使用独立连续排空循环，不受该间隔限制。</summary>
    public int CollectIntervalSeconds { get; set; } = 60;

    /// <summary>
    /// CPU 异常时是否为 Top 进程生成一次内存转储。默认关闭：dump 可能很大、包含敏感数据，
    /// 且会短暂阻塞目标进程；排障时在单台机器上显式开启并限制目录/保留。
    /// </summary>
    public bool CaptureProcessDumpOnAnomaly { get; set; } = false;

    /// <summary>内存转储目录；默认位于 ProgramData，不写入发布目录。</summary>
    public string ProcessDumpDirectory { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "SharePointMonitoring", "Agent", "dumps");

    /// <summary>每天最多生成多少个 dump，避免持续高 CPU 把磁盘写满。</summary>
    public int ProcessDumpMaxPerDay { get; set; } = 3;

    /// <summary>心跳间隔秒。</summary>
    public int HeartbeatIntervalSeconds { get; set; } = 60;

    /// <summary>应用池和关键服务状态采集间隔秒，默认 5 分钟，避免跟随日志快循环频繁启动外部命令。</summary>
    public int StateCollectionIntervalSeconds { get; set; } = 300;

    /// <summary>ULS 日志目录（SharePoint LOGS）。空表示不采集 ULS。</summary>
    public string? UlsLogDirectory { get; set; }

    /// <summary>
    /// 首次发现 ULS 文件且没有游标时回读最近多少天。默认 3 天；更旧文件从末尾建游标。
    /// 实时最新文件始终优先，历史回补只使用剩余资源。
    /// </summary>
    public int InitialUlsLookbackDays { get; set; } = 3;

    /// <summary>启用 Windows PerfCounter 采集。</summary>
    public bool EnablePerfCounter { get; set; } = false;

    /// <summary>启用 Windows Event Log 采集。</summary>
    public bool EnableEventLog { get; set; } = false;

    /// <summary>启用应用池采集（仅 IIS 服务器）。</summary>
    public bool EnableAppPool { get; set; } = false;

    /// <summary>启用关键服务状态采集。</summary>
    public bool EnableServiceStatus { get; set; } = false;

    /// <summary>R3：关键服务状态采集的服务列表（默认 SharePoint/IIS/SQL/Distributed Cache 6 项）。</summary>
    public string[] WindowsServiceNames { get; set; } = Monitoring.Agent.Collectors.ServiceStatusCollector.DefaultServices;

    // ============ 模块化控制（总 PRD v2 第 5/6 章，R1）============
    // 新安装默认全关（Fail-Closed）；本地配置可启用，Web 可三态远程控制。
    // 旧 Enable* 开关保留为兼容映射：显式设置过时按旧值初始化对应模块。

    /// <summary>Agent:Modules 字典，键为 AgentModuleCatalog 白名单（IisTraffic/UlsErrors/WindowsEventLog/Performance/IisAppPools/WindowsServices）。</summary>
    public Dictionary<string, AgentModuleOptions> Modules { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>远程配置通道（Web 三态控制）。</summary>
    public RemoteConfigurationOptions RemoteConfiguration { get; set; } = new();

    /// <summary>本地模块开关（不含中心三态覆盖）；默认全关（fail-closed，总 PRD v2 第 5 章）。</summary>
    public bool IsModuleEnabledLocally(string moduleKey)
    {
        if (Modules != null && Modules.TryGetValue(moduleKey, out var m))
            return m.Enabled;
        // 兼容映射：旧开关显式开启时对应模块开启；新部署未配置任何模块时全部关闭。
        return moduleKey switch
        {
            "IisTraffic" => false,
            "UlsErrors" => !string.IsNullOrWhiteSpace(UlsLogDirectory),
            "WindowsEventLog" => EnableEventLog,
            "Performance" => EnablePerfCounter,
            "IisAppPools" => EnableAppPool,
            "WindowsServices" => EnableServiceStatus,
            _ => false
        };
    }

    /// <summary>本地是否允许 Web 远程覆盖该模块。</summary>
    public bool AllowRemoteOverride(string moduleKey)
        => Modules != null && Modules.TryGetValue(moduleKey, out var m) ? m.AllowRemoteOverride : true;

    public int ModuleInitialLookbackDays(string moduleKey)
        => Modules != null && Modules.TryGetValue(moduleKey, out var m) && m.InitialLookbackDays > 0
            ? m.InitialLookbackDays
            : InitialIisLookbackDays;

    public AgentModuleOptions ModuleOrNew(string moduleKey)
        => Modules != null && Modules.TryGetValue(moduleKey, out var m) ? m : new AgentModuleOptions();

    /// <summary>
    /// Agent 侧预聚合（边采边聚）。开启后：正常请求在本地聚合成 5 分钟 summary 直接上报，
    /// 不再逐条传输/入库；只逐条上报异常请求（慢/错/敏感动作）明细。
    /// 砍网络与中心写入吞吐（海量场景关键）。开启时中心须同步置 Monitoring:AgentSideAggregation=true
    /// 以停用中心从 raw 的重复聚合。GB 级日志生产默认 true。
    /// </summary>
    public bool AgentSideAggregation { get; set; } = true;

    /// <summary>
    /// 是否对 IIS 明细的用户名 / 客户端 IP / 查询串做 SHA256 脱敏。
    /// 默认 false：内网环境保留明文，便于定位"哪个用户/IP/请求在拖慢系统"。
    /// 置 true 可在隐私合规场景下重新启用脱敏（设计文档 15.3）。注意：lineKey 幂等键始终为 hash，不受此开关影响。
    /// </summary>
    public bool MaskSensitiveData { get; set; } = false;
}

/// <summary>Monitoring.Agent 的 Windows Job Object 资源限制。</summary>
public sealed class AgentResourceLimitOptions
{
    /// <summary>是否启用操作系统级硬限制。</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// 整台服务器 CPU 硬上限百分比，而不是单核百分比。例如 8 逻辑核上的 10% 约等于 0.8 核。
    /// </summary>
    public int CpuHardLimitPercent { get; set; } = 10;

    /// <summary>
    /// 可选 CPU 软阈值；0 表示关闭。生产默认只依赖 Windows 10% 硬限流，让 Agent 尽量使用允许的 CPU。
    /// </summary>
    public int CpuSoftLimitPercent { get; set; } = 0;

    /// <summary>Agent Job 内全部进程合计的已提交内存硬上限（MiB）。默认 3072 MiB = 3 GiB。</summary>
    public int MemoryHardLimitMb { get; set; } = 3072;

    /// <summary>达到该进程 Private Bytes（MiB）时暂停本轮非关键采集。</summary>
    public int MemorySoftLimitMb { get; set; } = 2816;

    /// <summary>CPU/内存软阈值采样间隔秒。</summary>
    public int MonitorIntervalSeconds { get; set; } = 5;

    /// <summary>
    /// 无法应用硬限制时是否拒绝启动。生产默认 true，避免运维误以为限制已经生效。
    /// 非 Windows 开发环境会记录提示并跳过，不触发失败。
    /// </summary>
    public bool FailStartupIfCannotApply { get; set; } = true;

    public void Validate()
    {
        if (!Enabled) return;
        if (CpuHardLimitPercent is < 1 or > 100)
            throw new InvalidOperationException("Agent:ResourceLimits:CpuHardLimitPercent 必须在 1-100 之间");
        if (CpuSoftLimitPercent < 0 || CpuSoftLimitPercent >= CpuHardLimitPercent)
            throw new InvalidOperationException("Agent:ResourceLimits:CpuSoftLimitPercent 必须为 0（关闭）或小于 CPU 硬上限");
        if (MemoryHardLimitMb < 128)
            throw new InvalidOperationException("Agent:ResourceLimits:MemoryHardLimitMb 不能小于 128 MiB");
        if (MemorySoftLimitMb < 64 || MemorySoftLimitMb >= MemoryHardLimitMb)
            throw new InvalidOperationException("Agent:ResourceLimits:MemorySoftLimitMb 必须至少为 64 MiB 且小于内存硬上限");
        if (MonitorIntervalSeconds is < 1 or > 60)
            throw new InvalidOperationException("Agent:ResourceLimits:MonitorIntervalSeconds 必须在 1-60 之间");
    }
}

/// <summary>单个采集模块的本地配置（总 PRD v2 6.1）。默认全关。</summary>
public sealed class AgentModuleOptions
{
    /// <summary>本地启用开关；默认 false（Fail-Closed）。</summary>
    public bool Enabled { get; set; }

    /// <summary>false 时 Web 无法远程开启该模块（LocalLocked）。</summary>
    public bool AllowRemoteOverride { get; set; } = true;

    /// <summary>首次启用最多回读天数（IIS/ULS/EventLog）。</summary>
    public int InitialLookbackDays { get; set; } = 3;

    /// <summary>可选：模块独立采集周期（秒）；0 表示用全局默认。</summary>
    public int IntervalSeconds { get; set; }
}

/// <summary>远程配置通道（总 PRD v2 6.4）：配置轮询与心跳解耦。</summary>
public sealed class RemoteConfigurationOptions
{
    /// <summary>false 时本地完全关闭远程配置通道（LocalControlOnly），Web 修改不生效。</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>配置版本轮询间隔（秒），默认 30s；心跳默认 60s 独立运行。</summary>
    public int PollIntervalSeconds { get; set; } = 30;
}
