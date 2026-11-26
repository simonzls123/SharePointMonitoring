using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Monitoring.Infrastructure.Entities;

/// <summary>
/// sp_audit_event 表：SharePoint 用户操作审计（来自 SPAuditQuery，经 Archive.Agent 上报）。
/// 与 audit_log（中心系统自身操作审计）刻意分离，语义和容量都不同。
/// 这是"谁-何时-对哪个文档-做了什么动作"的权威记录，补 IIS 日志的对象级语义盲区。
/// </summary>
[Table("sp_audit_event")]
public class SpAuditEvent
{
    [Key] public long Id { get; set; }
    [MaxLength(100)] public string? FarmId { get; set; }
    public Guid SiteId { get; set; }
    public Guid? WebId { get; set; }
    public Guid? ListId { get; set; }
    public int? ItemId { get; set; }
    [MaxLength(50)] public string? ItemType { get; set; }
    /// <summary>原始事件类型（View/Update/Delete/Move/Copy/CheckOut/CheckIn/SecRoleBindUpdate...）。</summary>
    [MaxLength(50)] public string EventType { get; set; } = string.Empty;
    /// <summary>归并后的可读类别（查看/编辑/删除/移动/权限变更...）。</summary>
    [MaxLength(50)] public string? ActionCategory { get; set; }
    [MaxLength(256)] public string? UserLogin { get; set; }
    /// <summary>文档/对象 server-relative URL。</summary>
    [MaxLength(2000)] public string? DocLocation { get; set; }
    public DateTime OccurredUtc { get; set; }
    public DateTime IngestedAt { get; set; }
    public string? EventDataXml { get; set; }
    /// <summary>去重键（SiteId|ItemId|Occurred|EventType|User|Doc 的 hash），唯一约束防重复上报。</summary>
    [MaxLength(64)] public string DedupKey { get; set; } = string.Empty;
}

/// <summary>
/// sp_view_access 表：View（读取/浏览）访问热度聚合。
/// View 是审计海量根源（一次点击 100+ 条），不逐条存，而是按 (用户, 文档, 天) 聚合计数——
/// 既能权威回答"谁哪天看了哪个文档多少次"（完整可追溯，含低频高危访问），又把量从 ~GB/天 压到 ~万行/天。
/// 看板的 Top10 热门文档/活跃用户是基于本表的查询，而非存储裁剪。
/// </summary>
[Table("sp_view_access")]
public class SpViewAccess
{
    [Key] public long Id { get; set; }
    [MaxLength(100)] public string? FarmId { get; set; }
    public Guid SiteId { get; set; }
    [MaxLength(256)] public string? UserLogin { get; set; }
    [MaxLength(2000)] public string? DocLocation { get; set; }
    public int? ItemId { get; set; }
    /// <summary>访问日期（UTC 当天 00:00）。</summary>
    public DateTime AccessDate { get; set; }
    public long AccessCount { get; set; }
    public DateTime FirstAtUtc { get; set; }
    public DateTime LastAtUtc { get; set; }
    /// <summary>聚合分组键 hash(SiteId|UserLogin|DocLocation|AccessDate)，唯一约束支撑 upsert 累加（DocLocation 过长不能直接进唯一索引）。</summary>
    [MaxLength(64)] public string GroupKey { get; set; } = string.Empty;
}
