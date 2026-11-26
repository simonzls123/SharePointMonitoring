using Monitoring.Domain.Enums;

namespace Monitoring.Domain.Models;

/// <summary>评分分项类别。对应 site_risk_score_daily 的七个分项字段。</summary>
public enum ScoreCategory
{
    Capacity,
    Growth,
    Traffic,
    SlowRequest,
    SqlPressure,
    Operation,
    Governance
}

/// <summary>
/// Site 风险评分输入。对应设计文档 12.1「评分输入」。
/// 容量类用字节，占比类用 0..1 小数，布尔类由上游聚合/预警判定。
/// </summary>
public sealed class SiteScoreInput
{
    public long SiteCollectionId { get; init; }
    public string SiteUrl { get; init; } = string.Empty;

    /// <summary>Site 当前容量（字节）。</summary>
    public long SiteStorageBytes { get; init; }

    /// <summary>Site 最近 30 天增长（字节）。</summary>
    public long SiteGrowth30dBytes { get; init; }

    /// <summary>Site 占所在 Content DB 比例（0..1）。</summary>
    public double SiteShareOfContentDb { get; init; }

    /// <summary>所在 Content DB 当前容量（字节）。</summary>
    public long ContentDbSizeBytes { get; init; }

    /// <summary>访问量是否进入全场 Top 10%。</summary>
    public bool TrafficInTop10Percent { get; init; }

    /// <summary>占全场请求量比例（0..1）。</summary>
    public double RequestShareOfFarm { get; init; }

    /// <summary>占全场慢请求比例（0..1）。</summary>
    public double SlowRequestShareOfFarm { get; init; }

    /// <summary>API 请求量是否进入全场 Top 10%。</summary>
    public bool ApiRequestInTop10Percent { get; init; }

    /// <summary>API P95 是否高于全场平均 2 倍。</summary>
    public bool ApiP95AboveFarmAvg2x { get; init; }

    /// <summary>所属 Content DB 是否持续出现 SQL 阻塞。</summary>
    public bool ContentDbBlockingPersistent { get; init; }

    /// <summary>所属 Content DB 是否出现 I/O 红色预警。</summary>
    public bool ContentDbIoRedAlert { get; init; }

    /// <summary>备份或恢复窗口是否超过 RTO。</summary>
    public bool BackupExceedsRto { get; init; }

    /// <summary>版本占比（0..1）。</summary>
    public double VersionRatio { get; init; }

    /// <summary>180 天未访问内容占比（0..1）。</summary>
    public double ColdData180dRatio { get; init; }

    /// <summary>唯一权限数量是否过多。</summary>
    public bool UniquePermissionExcessive { get; init; }
}

/// <summary>单条评分依据。对应 reason_json 中每一项，可在页面展开查看（12.2 规则5）。</summary>
public sealed record ScoreReason(
    string Code,
    string Description,
    double Points,
    string TriggerValue,
    string Threshold,
    ScoreCategory Category);

/// <summary>Site 风险评分结果。对应 site_risk_score_daily。</summary>
public sealed class SiteScoreResult
{
    public long SiteCollectionId { get; init; }
    public double CapacityScore { get; set; }
    public double GrowthScore { get; set; }
    public double TrafficScore { get; set; }
    public double SlowRequestScore { get; set; }
    public double SqlPressureScore { get; set; }
    public double OperationScore { get; set; }
    public double GovernanceScore { get; set; }
    public double TotalScore { get; set; }

    public RecommendationType Recommendation { get; set; }
    public string RecommendationLabel { get; set; } = string.Empty;
    public string RecommendationReason { get; set; } = string.Empty;
    public IReadOnlyList<string> SecondaryActions { get; set; } = Array.Empty<string>();

    public List<ScoreReason> Reasons { get; } = new();
    public string ReasonJson { get; set; } = "[]";
}

/// <summary>建议决策结果。</summary>
public sealed record RecommendationDecision(
    RecommendationType Primary,
    string Label,
    string Reason,
    IReadOnlyList<string> SecondaryActions);
