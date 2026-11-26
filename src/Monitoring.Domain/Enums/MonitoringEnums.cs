namespace Monitoring.Domain.Enums;

/// <summary>
/// IIS 请求主类型。对应设计文档 7.1.4「主类型建议」。
/// 采用「主类型 + 标签」模型，主类型唯一，标签可叠加。
/// </summary>
public enum RequestType
{
    /// <summary>页面请求：.aspx 或 /_layouts/15/。</summary>
    Page,

    /// <summary>SharePoint REST API：/_api/。</summary>
    RestApi,

    /// <summary>CSOM 请求：/_vti_bin/client.svc。</summary>
    CsomApi,

    /// <summary>其它 SOAP/_vti_bin 服务（非 client.svc）。</summary>
    SoapService,

    /// <summary>搜索请求：/_api/search 或搜索页面。</summary>
    Search,

    /// <summary>文档或附件请求。</summary>
    Document,

    /// <summary>静态资源：.js/.css/.png 等。</summary>
    Static,

    /// <summary>未分类请求。</summary>
    Other
}

/// <summary>
/// IIS 请求标签。对应设计文档 7.1.4「标签建议」。同一请求可叠加多个标签。
/// </summary>
[Flags]
public enum RequestTag
{
    None = 0,

    /// <summary>响应字节超过 50MB。</summary>
    LargeDownload = 1 << 0,

    /// <summary>Office 客户端访问。</summary>
    OfficeClient = 1 << 1,

    /// <summary>HTTP 4xx。</summary>
    Error4xx = 1 << 2,

    /// <summary>HTTP 5xx。</summary>
    Error5xx = 1 << 3,

    /// <summary>超过慢请求阈值。</summary>
    SlowRequest = 1 << 4,

    /// <summary>未能匹配 Site。</summary>
    UnmappedSite = 1 << 5,

    /// <summary>IIS 集成认证的 401 握手，不计入业务动态 RPS。</summary>
    Auth401 = 1 << 6
}

/// <summary>预警等级。对应 PRD 11.1 与设计文档 alert_event.alert_level。</summary>
public enum AlertLevel
{
    /// <summary>信息：趋势变化，不影响业务。</summary>
    Info,

    /// <summary>黄色：存在风险，需要处理计划。</summary>
    Yellow,

    /// <summary>红色：可能或已经影响业务。</summary>
    Red
}

/// <summary>预警状态机。对应设计文档 11.3。</summary>
public enum AlertStatus
{
    /// <summary>新产生。</summary>
    Open,

    /// <summary>已确认。</summary>
    Acknowledged,

    /// <summary>静默中。</summary>
    Suppressed,

    /// <summary>指标恢复。</summary>
    Resolved,

    /// <summary>人工关闭。</summary>
    Closed
}

/// <summary>Content DB / 通用容量风险等级。对应 content_db_daily_snapshot.risk_level。</summary>
public enum RiskLevel
{
    Normal,
    Yellow,
    Red
}

/// <summary>
/// Site 部署建议动作。对应 PRD 6.1「建议动作」与设计文档 12.3 / 12.4。
/// </summary>
public enum RecommendationType
{
    /// <summary>0-30 分：保持现状，持续监控。</summary>
    Keep,

    /// <summary>31-60 分：需要治理（清理版本、归档冷数据、优化权限）。</summary>
    Govern,

    /// <summary>冷数据占比高：优先归档冷数据。</summary>
    ArchiveColdData,

    /// <summary>版本占比高：治理版本策略。</summary>
    GovernVersion,

    /// <summary>61-85 分：建议规划独立 Content DB。</summary>
    PlanSplitContentDb,

    /// <summary>访问/慢请求集中且 SQL 压力不高：评估独立 Web Application 或 App Pool。</summary>
    EvaluateIsolateWebApp,

    /// <summary>86 分以上：高优先级拆分，必要时独立 Web Application 或 App Pool。</summary>
    HighPrioritySplit
}

/// <summary>服务器角色。对应 server_node.server_role。</summary>
public enum ServerRole
{
    WFE,
    APP,
    SEARCH,
    SQL,
    MONITOR
}

/// <summary>分位计算质量。对应设计文档 10.1：精确或近似。</summary>
public enum PercentileQuality
{
    /// <summary>使用窗口内原始明细精确计算。</summary>
    Exact,

    /// <summary>请求量超上限，使用直方图/近似算法。</summary>
    Approximate
}
