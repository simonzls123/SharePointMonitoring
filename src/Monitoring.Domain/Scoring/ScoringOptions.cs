namespace Monitoring.Domain.Scoring;

/// <summary>
/// 评分阈值与权重配置。默认值严格对应设计文档 12.2 评分规则表。
/// 满足非功能需求「阈值、评分权重可配置」。
/// </summary>
public sealed class ScoringOptions
{
    public const long GB = 1024L * 1024 * 1024;

    // —— 阈值（GB / 比例）——
    public int SiteCapacityYellowGb { get; set; } = 80;
    public int SiteCapacityRedGb { get; set; } = 150;
    public int SiteGrowth30dGb { get; set; } = 20;
    public double ContentDbShareThreshold { get; set; } = 0.50;
    public int ContentDbYellowGb { get; set; } = 160;
    public int ContentDbRedGb { get; set; } = 200;
    public double RequestShareThreshold { get; set; } = 0.30;
    public double SlowRequestShareThreshold { get; set; } = 0.30;
    public double VersionRatioThreshold { get; set; } = 0.30;
    public double ColdDataRatioThreshold { get; set; } = 0.50;

    // —— 权重（分值）——
    public double SiteCapacityYellowPoints { get; set; } = 15;
    public double SiteCapacityRedPoints { get; set; } = 30;
    public double Growth30dPoints { get; set; } = 20;
    public double ContentDbSharePoints { get; set; } = 20;
    public double ContentDbYellowPoints { get; set; } = 20;
    public double ContentDbRedPoints { get; set; } = 35;
    public double TrafficTop10Points { get; set; } = 15;
    public double RequestSharePoints { get; set; } = 20;
    public double SlowRequestSharePoints { get; set; } = 20;
    public double ApiTop10Points { get; set; } = 15;
    public double ApiP95Points { get; set; } = 15;
    public double BlockingPoints { get; set; } = 20;
    public double IoRedPoints { get; set; } = 20;
    public double BackupRtoPoints { get; set; } = 30;
    public double VersionPoints { get; set; } = 10;
    public double UniquePermissionPoints { get; set; } = 10;
    public double ColdDataPoints { get; set; } = -10;

    // —— 结论区间（12.3）——
    public int KeepMax { get; set; } = 30;     // 0-30 保持
    public int GovernMax { get; set; } = 60;    // 31-60 治理
    public int PlanSplitMax { get; set; } = 85; // 61-85 规划拆库；86+ 高优先级

    public static readonly ScoringOptions Default = new();
}
