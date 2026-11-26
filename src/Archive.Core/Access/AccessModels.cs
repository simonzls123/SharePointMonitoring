using System;

namespace Archive.Core.Access
{
    /// <summary>
    /// 单个文档的访问热度汇总（PRD v3 R3，表 doc_access_summary 的核心视图）。
    /// 由独立采集组件（Access.Collector）从 SPAudit / IIS 日志汇总后上报。
    /// </summary>
    public sealed class DocAccessSummary
    {
        public string SiteUrl { get; set; } = string.Empty;
        /// <summary>规范化文档 URL（AccessUrlNormalizer 输出，全小写）。</summary>
        public string DocUrlNorm { get; set; } = string.Empty;
        public DateTime? LastAccessUtc { get; set; }
        public DateTime? LastViewUtc { get; set; }
        public DateTime? LastWriteUtc { get; set; }
        public int AccessCount30d { get; set; }
        public int AccessCount180d { get; set; }
        public int AccessCount365d { get; set; }
        /// <summary>数据来源标记：Audit / IIS（可组合，如 "Audit,IIS"）。</summary>
        public string? Sources { get; set; }
        public DateTime UpdatedAt { get; set; }

    public int CountForWindow(int windowDays)
            => windowDays <= 30 ? AccessCount30d : windowDays <= 180 ? AccessCount180d : AccessCount365d;
    }

    /// <summary>
    /// 单用户对单文档、单天的访问次数（表 sp_view_access 的采集侧来源）。
    ///
    /// 现场背景（2026-09-22）：`sp_view_access` 原来只由 SharePoint 审计的 View 事件产生，
    /// 而现场实测"直接下载/预览文档不产生 View 审计"→ 表长期为空、"访问热度"页签永久空态。
    /// 但 IIS 日志里**有认证用户名**（`cs-username`，如 `i:0#.w|CONTOSO\svc-monitoring`），
    /// 所以由 Access.Collector 从 IIS 日志聚出"谁在什么时候看了哪个文档"，
    /// 与审计口径共用同一个 upsert 键（siteId|user|doc|yyyyMMdd），两个来源天然合并而不重复计数。
    /// </summary>
    public sealed class DocUserAccessSummary
    {
        public string SiteUrl { get; set; } = string.Empty;
        /// <summary>已去声明前缀的登录名（CONTOSO\svc-monitoring）。</summary>
        public string UserLogin { get; set; } = string.Empty;
        public string DocUrlNorm { get; set; } = string.Empty;
        /// <summary>访问日期（UTC 当天 00:00）。</summary>
        public DateTime AccessDate { get; set; }
        public int AccessCount { get; set; }
        public DateTime FirstAtUtc { get; set; }
        public DateTime LastAtUtc { get; set; }
        public string? Sources { get; set; }
    }

    /// <summary>策略中的访问条件（PRD v3 R2）。</summary>
    public sealed class AccessConditionSpec
    {
        /// <summary>最近 N 天未访问。</summary>
        public int? LastAccessDays { get; set; }
        /// <summary>访问统计窗口（默认取 LastAccessDays，再默认 365）。</summary>
        public int? AccessWindowDays { get; set; }
        /// <summary>窗口内访问次数上限（0 = 仅零访问文件）。</summary>
        public int? MaxAccessCountInWindow { get; set; }
        /// <summary>只归档从未访问过的文件。</summary>
        public bool NeverAccessedOnly { get; set; }

        public bool HasAny => LastAccessDays.HasValue || MaxAccessCountInWindow.HasValue || NeverAccessedOnly;

        public int EffectiveWindowDays
            => AccessWindowDays ?? LastAccessDays ?? 365;
    }

    public enum AccessDecisionKind
    {
        /// <summary>满足访问条件（或未配置访问条件）。</summary>
        Match,
        /// <summary>不满足访问条件（近期被访问 / 次数超限）。</summary>
        NoMatch,
        /// <summary>访问数据不足（可信起点缺失或晚于所需窗口）——必须按"不自动归档"处理。</summary>
        InsufficientData
    }

    public sealed class AccessDecision
    {
        public AccessDecisionKind Kind { get; set; }
        public string Reason { get; set; } = string.Empty;
        public static AccessDecision Match(string reason) => new AccessDecision { Kind = AccessDecisionKind.Match, Reason = reason };
        public static AccessDecision NoMatch(string reason) => new AccessDecision { Kind = AccessDecisionKind.NoMatch, Reason = reason };
        public static AccessDecision Insufficient(string reason) => new AccessDecision { Kind = AccessDecisionKind.InsufficientData, Reason = reason };
    }

    /// <summary>采集组件健康度（PRD v3 R10「访问采集观测」）。</summary>
    public sealed class AccessCollectorState
    {
        public string CollectorId { get; set; } = string.Empty;
        public string? SiteUrl { get; set; }
        public string Source { get; set; } = string.Empty;
        public DateTime? WatermarkUtc { get; set; }
        /// <summary>数据可信起点：审计开启时刻 / IIS 最早日志时间。</summary>
        public DateTime? TrustedSinceUtc { get; set; }
        public DateTime? LastOkUtc { get; set; }
        public string? LastError { get; set; }
    }
}
