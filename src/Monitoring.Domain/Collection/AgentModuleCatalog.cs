namespace Monitoring.Domain.Collection;

/// <summary>Web 三态覆盖模式（总 PRD v2 6.2）。</summary>
public enum RemoteOverrideMode
{
    Inherit = 0,   // 跟随本地 Enabled
    Enabled = 1,   // 中心要求开启
    Disabled = 2,  // 中心要求关闭
}

/// <summary>模块运行状态（总 PRD v2 第 7 章状态机）。</summary>
public enum AgentModuleRuntimeState
{
    Disabled = 0,
    Starting = 1,
    Running = 2,
    Blocked = 3,           // 依赖未满足（如 QueryPlan 依赖 TopSql）
    PermissionDenied = 4,  // 权限不足（不自动扩大权限）
    NotApplicable = 5,     // 实例/节点角色不适用
    Degraded = 6,          // 运行失败、非法配置或数据新鲜度异常
    Failed = 7,
}

/// <summary>生效配置来源（总 PRD v2 6.3）。</summary>
public enum AgentModuleConfigSource
{
    Local = 0,            // 本地配置（中心未覆盖或 Inherit）
    Web = 1,              // 中心三态覆盖生效
    LocalLocked = 2,      // 本地 AllowRemoteOverride=false，Web 无法覆盖
    LocalControlOnly = 3, // 本地关闭远程配置通道 RemoteConfiguration.Enabled=false
}

/// <summary>模块定义：白名单键 + 默认参数（总 PRD v2 第 5 章模块目录）。</summary>
public sealed record AgentModuleDefinition(
    string ModuleKey,
    string AgentType,      // Monitoring.Agent / Monitoring.SqlCollector
    string DisplayName,
    bool IsCore,           // Core 高频 vs Diagnostics 低频
    int DefaultIntervalSeconds = 60,
    int DefaultTopN = 0);

/// <summary>模块目录：服务端白名单，Web/Agent 只允许操作这里定义的键。</summary>
public static class AgentModuleCatalog
{
    public const string MonitoringAgentType = "Monitoring.Agent";
    public const string SqlCollectorType = "Monitoring.SqlCollector";

    public static readonly IReadOnlyDictionary<string, AgentModuleDefinition> All =
        new Dictionary<string, AgentModuleDefinition>(StringComparer.OrdinalIgnoreCase)
        {
            // ---- Monitoring.Agent（6 模块）----
            ["IisTraffic"] = new("IisTraffic", MonitoringAgentType, "IIS 访问流量", IsCore: true),
            ["UlsErrors"] = new("UlsErrors", MonitoringAgentType, "ULS 错误日志", IsCore: true),
            ["WindowsEventLog"] = new("WindowsEventLog", MonitoringAgentType, "Windows 事件日志", IsCore: true),
            ["Performance"] = new("Performance", MonitoringAgentType, "性能计数器", IsCore: true, DefaultIntervalSeconds: 60),
            ["IisAppPools"] = new("IisAppPools", MonitoringAgentType, "应用池状态", IsCore: true, DefaultIntervalSeconds: 300),
            ["WindowsServices"] = new("WindowsServices", MonitoringAgentType, "关键服务状态", IsCore: true, DefaultIntervalSeconds: 300),
            ["ProcessMonitoring"] = new("ProcessMonitoring", MonitoringAgentType, "进程资源与趋势", IsCore: true, DefaultIntervalSeconds: 5),
            ["ProcessActivity"] = new("ProcessActivity", MonitoringAgentType, "进程方法活动诊断", IsCore: false, DefaultIntervalSeconds: 5),
            // ---- Monitoring.SqlCollector（12 模块）----
            ["Connections"] = new("Connections", SqlCollectorType, "SQL 连接数", IsCore: true),
            ["SqlPerformance"] = new("SqlPerformance", SqlCollectorType, "SQL 实例容量指标", IsCore: true),
            ["ActiveRequests"] = new("ActiveRequests", SqlCollectorType, "活跃请求与阻塞", IsCore: true),
            ["WaitStats"] = new("WaitStats", SqlCollectorType, "Wait 增量", IsCore: true, DefaultIntervalSeconds: 300, DefaultTopN: 30),
            ["FileIo"] = new("FileIo", SqlCollectorType, "文件 I/O 延迟", IsCore: true, DefaultIntervalSeconds: 300),
            ["TempDb"] = new("TempDb", SqlCollectorType, "TempDB 空间", IsCore: true),
            ["Deadlocks"] = new("Deadlocks", SqlCollectorType, "死锁事件", IsCore: true),
            ["DatabaseCapacity"] = new("DatabaseCapacity", SqlCollectorType, "数据库容量与日志使用率", IsCore: true, DefaultIntervalSeconds: 300),
            ["BackupHistory"] = new("BackupHistory", SqlCollectorType, "备份历史", IsCore: false, DefaultIntervalSeconds: 3600),
            ["TopSql"] = new("TopSql", SqlCollectorType, "Top SQL", IsCore: false, DefaultIntervalSeconds: 1800, DefaultTopN: 20),
            ["QueryPlan"] = new("QueryPlan", SqlCollectorType, "执行计划", IsCore: false, DefaultIntervalSeconds: 1800),
            ["IndexHealth"] = new("IndexHealth", SqlCollectorType, "索引健康", IsCore: false, DefaultIntervalSeconds: 7200),
            ["AvailabilityGroup"] = new("AvailabilityGroup", SqlCollectorType, "AG 副本状态", IsCore: false, DefaultIntervalSeconds: 300),
        };

    public static bool IsValidModuleKey(string moduleKey)
        => moduleKey != null && All.ContainsKey(moduleKey);

    public static bool IsValidForAgentType(string agentType, string moduleKey)
        => moduleKey != null && All.TryGetValue(moduleKey, out var def) && def.AgentType == agentType;

    public static string ParseOverrideMode(string? value)
        => string.Equals(value, "Enabled", StringComparison.OrdinalIgnoreCase) ? "Enabled"
         : string.Equals(value, "Disabled", StringComparison.OrdinalIgnoreCase) ? "Disabled"
         : "Inherit";
}
