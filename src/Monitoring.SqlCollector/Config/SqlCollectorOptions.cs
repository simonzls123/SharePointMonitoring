namespace Monitoring.SqlCollector.Config;

/// <summary>SQL Collector 配置（部署在中心服务器，远程只读 DMV）。</summary>
public sealed class SqlCollectorOptions
{
    /// <summary>
    /// 被监控 SQL Server 的只读连接串。SQL Server 2019 的核心采集只要求 VIEW SERVER STATE；
    /// 数据库级查询还会通过 HAS_DBACCESS 过滤，只统计该登录实际可访问的数据库。
    /// </summary>
    public string ConnectionString { get; set; } = "";

    /// <summary>
    /// SharePointMonitoring 监控库写入连接串。与只读采集连接完全分离；生产使用 Windows 集成认证、
    /// 加密 TDS，并只授予 monitoring_sql_collector_ingest 角色（存储过程和 TVP 权限，无表 DML）。
    /// </summary>
    public string MonitoringConnectionString { get; set; } = "";

    /// <summary>写入身份标识；空时自动使用 SQLCOLLECTOR-{SqlServerId}。</summary>
    public string? CollectorId { get; set; }

    /// <summary>生产写入连接必须启用加密；证书是否受信任由连接串配置。</summary>
    public bool RequireSecureWriteTransport { get; set; } = true;

    /// <summary>生产写入连接必须使用 Windows 集成认证，避免在服务配置中落地 SQL 密码。</summary>
    public bool RequireIntegratedWriteSecurity { get; set; } = true;

    /// <summary>TVP 批量写入存储过程命令超时秒。</summary>
    public int WriteCommandTimeoutSeconds { get; set; } = 120;

    /// <summary>中心分配的 SQL server_node 主键。</summary>
    public long SqlServerId { get; set; } = 4;

    /// <summary>单条 DMV 查询超时秒（设计文档 7.3.12）。</summary>
    public int QueryTimeoutSeconds { get; set; } = 10;
    public int IntervalSeconds { get; set; } = 60;

    /// <summary>备份历史采集间隔（周期数）。默认每 60 个周期（约 1 小时）采一次，备份历史变化慢无需高频。</summary>
    public int BackupEveryNCycles { get; set; } = 60;

    /// <summary>Top SQL 采集间隔（诊断周期数）。诊断循环默认 300 秒，6 个周期约 30 分钟。</summary>
    public int TopQueryEveryNCycles { get; set; } = 6;
    /// <summary>Top SQL 取前 N（按累计 CPU）。</summary>
    public int TopQueryCount { get; set; } = 20;

    /// <summary>索引/统计信息健康采集间隔（诊断周期数）。诊断循环默认 300 秒，24 个周期约 2 小时。</summary>
    public int IndexHealthEveryNCycles { get; set; } = 24;

    /// <summary>AlwaysOn AG 采集间隔（诊断周期数）。诊断循环默认 300 秒，每个周期采集一次。</summary>
    public int AgEveryNCycles { get; set; } = 1;

    /// <summary>监控库暂不可用时的本地可靠缓存目录，恢复后按批补写。绝对路径（R0）：服务模式下相对路径会落到 System32。</summary>
    public string SpoolDirectory { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "SharePointMonitoring", "SqlCollector", "spool");

    /// <summary>spool 所在卷必须保留的最小可用空间；默认动态保留 5 GiB。默认目录：C:\ProgramData\SharePointMonitoring\SqlCollector\spool。</summary>
    public long SpoolMinFreeBytes { get; set; } = 5L * 1024 * 1024 * 1024;

    /// <summary>单批 SQL 存储过程写入最大尝试次数（含首次）。</summary>
    public int MaxUploadAttempts { get; set; } = 3;

    public string EffectiveCollectorId => string.IsNullOrWhiteSpace(CollectorId)
        ? $"SQLCOLLECTOR-{SqlServerId}"
        : CollectorId.Trim();

    // ============ 模块化控制（总 PRD v2 第 5 章，R1）============
    // 新安装默认全关（Fail-Closed）；本地配置可启用，Web 三态远程控制。

    /// <summary>SqlCollector:Modules 字典，键为 AgentModuleCatalog 白名单（12 个 SQL 模块）。</summary>
    public Dictionary<string, SqlCollectorModuleOptions> Modules { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>本地模块开关（默认全关）。</summary>
    public bool IsModuleEnabled(string moduleKey)
        => Modules != null && Modules.TryGetValue(moduleKey, out var m) ? m.Enabled : false;

    /// <summary>模块级锁：false 时 Web 无法远程覆盖该模块（LocalLocked）。</summary>
    public bool AllowRemoteOverride(string moduleKey)
        => Modules != null && Modules.TryGetValue(moduleKey, out var m) ? m.AllowRemoteOverride : true;

    /// <summary>远程配置通道（总 PRD v2 6.4）：与心跳解耦的独立轮询。</summary>
    public SqlCollectorRemoteConfigurationOptions RemoteConfiguration { get; set; } = new();

    /// <summary>资源硬限制（总 PRD v2 AC-13）：SqlCollector 与 Agent 一样受 3 GiB/10% 限制。</summary>
    public SqlCollectorResourceLimitOptions ResourceLimits { get; set; } = new();

    // ============ 控制面（R1-7：心跳与在线状态，总 PRD v2 6.4/13.1）============

    /// <summary>中心 Api 地址；为空则不心跳（离线部署）。</summary>
    public string CenterBaseUrl { get; set; } = "http://localhost:5000";

    /// <summary>控制面 Token（agent_token 表，agentId=CollectorId）；为空则不心跳。</summary>
    public string? ControlToken { get; set; }

    /// <summary>心跳间隔（秒），默认 60s。</summary>
    public int HeartbeatIntervalSeconds { get; set; } = 60;

    // ============ R4 正确性（总 PRD v2 第 12 章）============

    /// <summary>Wait 五分钟聚合：每窗口只写 TopN + Other 合计（默认 30 → 每实例约 8,928 行/日）。</summary>
    public int WaitTopN { get; set; } = 30;

    /// <summary>Wait 聚合窗口（秒），默认 300（5 分钟）。</summary>
    public int WaitWindowSeconds { get; set; } = 300;

    /// <summary>深度诊断（TopSql/IndexHealth/QueryPlan）独立超时（秒），默认 30；轻查询仍用 QueryTimeoutSeconds。</summary>
    public int DeepQueryTimeoutSeconds { get; set; } = 30;

    /// <summary>R4 三循环：诊断循环周期（秒），默认 300；高频 Core（60s）不等低频诊断与补传。</summary>
    public int DiagnosticsIntervalSeconds { get; set; } = 300;

    /// <summary>R4 三循环：spool 补传循环周期（秒），默认 30；独立于采集，不阻塞任何采集器。</summary>
    public int WriterFlushIntervalSeconds { get; set; } = 30;

    /// <summary>启动随机延迟上限（秒），错开多实例同时启动时的深度诊断峰值。</summary>
    public int StartupJitterSeconds { get; set; } = 30;

    /// <summary>深度诊断低峰窗口（如 "02:00-05:00"，服务器本地时间）；空 = 不限制。</summary>
    public string? DeepDiagnosticsWindow { get; set; }

    /// <summary>备份历史 watermark：只读最近 N 小时内的新备份（防全量重扫，0=不限制）。</summary>
    public int BackupWatermarkLookbackHours { get; set; } = 24;

    public string AgentVersion { get; set; } = "1.0.0";
}

/// <summary>单个 SQL 采集模块的本地配置（默认全关）。</summary>
public sealed class SqlCollectorModuleOptions
{
    /// <summary>本地启用开关；默认 false（Fail-Closed）。</summary>
    public bool Enabled { get; set; }

    /// <summary>false 时 Web 无法远程开启该模块（LocalLocked）。</summary>
    public bool AllowRemoteOverride { get; set; } = true;

    /// <summary>可选：模块独立采集周期（秒）；0 表示用全局默认。</summary>
    public int IntervalSeconds { get; set; }
}

/// <summary>SqlCollector 远程配置通道（总 PRD v2 6.4）：配置轮询与心跳解耦。</summary>
public sealed class SqlCollectorRemoteConfigurationOptions
{
    /// <summary>false 时本地完全关闭远程配置通道（LocalControlOnly），Web 修改不生效。</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>配置版本轮询间隔（秒），默认 30s；心跳默认 60s 独立运行。</summary>
    public int PollIntervalSeconds { get; set; } = 30;
}
