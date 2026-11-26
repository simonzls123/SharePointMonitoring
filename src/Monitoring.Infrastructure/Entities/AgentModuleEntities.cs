using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Monitoring.Infrastructure.Entities;

/// <summary>agent_module_desired_config 表：中心三态期望配置（总 PRD v2 9.1）。</summary>
[Table("agent_module_desired_config")]
public class AgentModuleDesiredConfig
{
    [Key] public long Id { get; set; }
    public long ServerNodeId { get; set; }
    [MaxLength(50)] public string ModuleKey { get; set; } = string.Empty;
    /// <summary>Inherit / Enabled / Disabled。</summary>
    [MaxLength(20)] public string RemoteOverrideMode { get; set; } = "Inherit";
    /// <summary>仅白名单非敏感参数（如 InitialLookbackDays/IntervalSeconds）。</summary>
    public string? SettingsJson { get; set; }
    public long ConfigVersion { get; set; }
    [MaxLength(200)] public string UpdatedBy { get; set; } = string.Empty;
    public DateTime UpdatedAt { get; set; }
    [MaxLength(500)] public string Reason { get; set; } = string.Empty;
}

/// <summary>agent_module_runtime_status 表：Agent 心跳回报的实际状态（总 PRD v2 9.3），只保留最新一行。</summary>
[Table("agent_module_runtime_status")]
public class AgentModuleRuntimeStatus
{
    [Key] public long Id { get; set; }
    public long ServerNodeId { get; set; }
    [MaxLength(50)] public string ModuleKey { get; set; } = string.Empty;
    public bool LocalEnabled { get; set; }
    /// <summary>本地锁（AC-04）：false 时 Web 更新返回 409（LocalLocked）。</summary>
    public bool AllowRemoteOverride { get; set; } = true;
    [MaxLength(20)] public string RemoteOverrideMode { get; set; } = "Inherit";
    public bool EffectiveEnabled { get; set; }
    /// <summary>Local / Web / LocalLocked / LocalControlOnly。</summary>
    [MaxLength(20)] public string ConfigSource { get; set; } = "Local";
    /// <summary>Available / RemoteDisabled / BlockedByLocalPolicy（AC-04，sql/33 迁移）。</summary>
    [MaxLength(30)] public string? RemoteControlState { get; set; }
    /// <summary>Disabled/Starting/Running/Blocked/PermissionDenied/NotApplicable/Degraded/Failed。</summary>
    [MaxLength(30)] public string RuntimeState { get; set; } = "Disabled";
    public long? AppliedConfigVersion { get; set; }
    public DateTime? LastAttemptUtc { get; set; }
    public DateTime? LastSuccessUtc { get; set; }
    /// <summary>退避中的下次重试时间（模块失败后指数退避；sql/49 迁移加列）。
    /// 运维需要它判断"模块是死了还是在等重试"。</summary>
    public DateTime? NextAttemptUtc { get; set; }
    [MaxLength(50)] public string? LastErrorCode { get; set; }
    [MaxLength(500)] public string? LastErrorMessage { get; set; }
    public long? DurationMs { get; set; }
    public long? RowCount { get; set; }
    public long? BacklogBytes { get; set; }
    public long? BacklogRecords { get; set; }
    public long? CursorLagSeconds { get; set; }
    public int ConsecutiveFailures { get; set; }
    public DateTime UpdatedAt { get; set; }
}
