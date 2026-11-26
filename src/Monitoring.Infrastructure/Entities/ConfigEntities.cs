using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Monitoring.Infrastructure.Entities;

/// <summary>environment 表（设计文档 9.1）。多环境区分：生产、测试、灾备。</summary>
[Table("environment")]
public class MonitoringEnvironment
{
    [Key] public long Id { get; set; }
    [MaxLength(100)] public string Name { get; set; } = string.Empty;
    [MaxLength(50)] public string Code { get; set; } = string.Empty;
    [MaxLength(500)] public string? Description { get; set; }
    public bool IsActive { get; set; } = true;
}

/// <summary>server_node 表。WFE/APP/SEARCH/SQL/MONITOR 节点与 Agent 状态。</summary>
[Table("server_node")]
public class ServerNode
{
    [Key] public long Id { get; set; }
    public long EnvironmentId { get; set; }
    [MaxLength(100)] public string ServerName { get; set; } = string.Empty;
    [MaxLength(50)] public string ServerRole { get; set; } = string.Empty;
    [MaxLength(50)] public string? IpAddress { get; set; }
    [MaxLength(100)] public string? AgentId { get; set; }
    [MaxLength(50)] public string? AgentVersion { get; set; }
    /// <summary>Agent 所在物理服务器名（PRD v3 R6/§5.1）。AgentId 可能带站点后缀，机器名单独登记，用于"服务器→网站集→槽位"三级观测。</summary>
    [MaxLength(200)] public string? MachineName { get; set; }
    /// <summary>Agent 角色：ARCHIVE / ACCESS_COLLECTOR / MONITORING（PRD v3 R6）。</summary>
    [MaxLength(50)] public string? AgentRole { get; set; }
    /// <summary>ARCHIVE Agent 绑定的网站集 URL（PRD V1.1 R1）；Agent 心跳上报登记，claim 按此路由。</summary>
    [MaxLength(1000)] public string? SiteUrl { get; set; }
    public DateTime? LastHeartbeat { get; set; }
    [MaxLength(30)] public string Status { get; set; } = "Offline";
    public double? AgentCpuPercent { get; set; }
    public long? AgentPrivateMemoryMb { get; set; }
    public bool? AgentResourceLimited { get; set; }
    public long? IisUnreadBytes { get; set; }
    public long? UlsUnreadBytes { get; set; }
    public int? IisCursorLagSeconds { get; set; }
    public int? UlsCursorLagSeconds { get; set; }
    public long? SpoolBytes { get; set; }
    public int? SpoolBatchCount { get; set; }
    public long? IisLinesProcessed { get; set; }
    public long? IisBytesProcessed { get; set; }
    public long? UlsLinesProcessed { get; set; }
    public long? UlsBytesProcessed { get; set; }

    // ---- AC-08：身份冲突状态（ServiceBlocked/IdentityConflict，sql/32 迁移）----
    [MaxLength(2000)] public string? IdentityBlockReason { get; set; }

    // ---- 节点配置版本（总 PRD v2 9.2，sql/28 迁移）----
    public long DesiredConfigVersion { get; set; }
    public long? AppliedConfigVersion { get; set; }
    public DateTime? LastConfigUpdatedAt { get; set; }
    public DateTime? LastConfigAppliedAt { get; set; }
}

/// <summary>web_application 表。</summary>
[Table("web_application")]
public class WebApplication
{
    [Key] public long Id { get; set; }
    public long EnvironmentId { get; set; }
    public Guid? SpId { get; set; }
    [MaxLength(200)] public string Name { get; set; } = string.Empty;
    [MaxLength(500)] public string Url { get; set; } = string.Empty;
    [MaxLength(200)] public string? Host { get; set; }
    [MaxLength(200)] public string? AppPool { get; set; }
    public bool IsActive { get; set; } = true;
}

/// <summary>content_database 表。</summary>
[Table("content_database")]
public class ContentDatabase
{
    [Key] public long Id { get; set; }
    public long EnvironmentId { get; set; }
    public Guid? SpId { get; set; }
    [MaxLength(200)] public string DbName { get; set; } = string.Empty;
    [MaxLength(200)] public string? SqlServer { get; set; }
    public long? WebApplicationId { get; set; }
    [MaxLength(50)] public string? Status { get; set; }
}

/// <summary>site_collection 表。一个 Site Collection 属于一个 Content DB。</summary>
[Table("site_collection")]
public class SiteCollection
{
    [Key] public long Id { get; set; }
    public long EnvironmentId { get; set; }
    public Guid? SpId { get; set; }
    [MaxLength(1000)] public string Url { get; set; } = string.Empty;
    [MaxLength(200)] public string? Host { get; set; }
    [MaxLength(800)] public string Path { get; set; } = "/";
    public long? WebApplicationId { get; set; }
    public long? ContentDatabaseId { get; set; }
    [MaxLength(200)] public string? Owner { get; set; }
    [MaxLength(200)] public string? SecondaryOwner { get; set; }
    [MaxLength(50)] public string? LockState { get; set; }
    public bool IsActive { get; set; } = true;
}
