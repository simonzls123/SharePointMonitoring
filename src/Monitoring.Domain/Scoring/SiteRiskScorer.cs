using System.Text.Encodings.Web;
using System.Text.Json;
using Monitoring.Domain.Models;

namespace Monitoring.Domain.Scoring;

/// <summary>
/// Site Collection 风险评分引擎。对应设计文档 12.2。
/// 严格实现评分规则表与消歧规则：
///  - 同类阶梯阈值取最高档，不重复累加（规则1、2）；
///  - 冷数据 -10 不掩盖容量风险，仅改变建议方向（规则3，由 RecommendationEngine 处理）；
///  - 所有评分项写入 reason_json，可追溯触发值与阈值（规则5）。
/// </summary>
public sealed class SiteRiskScorer
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false
    };

    private readonly ScoringOptions _options;
    private readonly RecommendationEngine _recommendationEngine;

    public SiteRiskScorer(ScoringOptions? options = null, RecommendationEngine? recommendationEngine = null)
    {
        _options = options ?? ScoringOptions.Default;
        _recommendationEngine = recommendationEngine ?? new RecommendationEngine(_options);
    }

    public SiteScoreResult Score(SiteScoreInput input)
    {
        if (input is null) throw new ArgumentNullException(nameof(input));

        var result = new SiteScoreResult { SiteCollectionId = input.SiteCollectionId };
        var reasons = result.Reasons;

        // —— 容量（Site 容量阶梯取最高档 + 占库 + Content DB 容量阶梯取最高档）——
        var siteGb = ToGb(input.SiteStorageBytes);
        if (input.SiteStorageBytes > (long)_options.SiteCapacityRedGb * ScoringOptions.GB)
            reasons.Add(new ScoreReason("SITE_CAP_RED", "Site Collection 容量 > 150GB",
                _options.SiteCapacityRedPoints, $"{siteGb:F1}GB", $">{_options.SiteCapacityRedGb}GB", ScoreCategory.Capacity));
        else if (input.SiteStorageBytes > (long)_options.SiteCapacityYellowGb * ScoringOptions.GB)
            reasons.Add(new ScoreReason("SITE_CAP_YELLOW", "Site Collection 容量 > 80GB",
                _options.SiteCapacityYellowPoints, $"{siteGb:F1}GB", $">{_options.SiteCapacityYellowGb}GB", ScoreCategory.Capacity));

        if (input.SiteShareOfContentDb > _options.ContentDbShareThreshold)
            reasons.Add(new ScoreReason("DB_SHARE_HIGH", "占所在 Content DB 超过 50%",
                _options.ContentDbSharePoints, $"{input.SiteShareOfContentDb:P1}", $">{_options.ContentDbShareThreshold:P0}", ScoreCategory.Capacity));

        var dbGb = ToGb(input.ContentDbSizeBytes);
        if (input.ContentDbSizeBytes > (long)_options.ContentDbRedGb * ScoringOptions.GB)
            reasons.Add(new ScoreReason("DB_CAP_RED", "所在 Content DB > 200GB",
                _options.ContentDbRedPoints, $"{dbGb:F1}GB", $">{_options.ContentDbRedGb}GB", ScoreCategory.Capacity));
        else if (input.ContentDbSizeBytes > (long)_options.ContentDbYellowGb * ScoringOptions.GB)
            reasons.Add(new ScoreReason("DB_CAP_YELLOW", "所在 Content DB > 160GB",
                _options.ContentDbYellowPoints, $"{dbGb:F1}GB", $">{_options.ContentDbYellowGb}GB", ScoreCategory.Capacity));

        // —— 增长 ——
        if (input.SiteGrowth30dBytes > (long)_options.SiteGrowth30dGb * ScoringOptions.GB)
            reasons.Add(new ScoreReason("GROWTH_30D", "30 天增长 > 20GB",
                _options.Growth30dPoints, $"{ToGb(input.SiteGrowth30dBytes):F1}GB", $">{_options.SiteGrowth30dGb}GB", ScoreCategory.Growth));

        // —— 访问 ——
        if (input.TrafficInTop10Percent)
            reasons.Add(new ScoreReason("TRAFFIC_TOP10", "访问量进入全场 Top 10%",
                _options.TrafficTop10Points, "Top10%", "Top10%", ScoreCategory.Traffic));
        if (input.RequestShareOfFarm > _options.RequestShareThreshold)
            reasons.Add(new ScoreReason("REQUEST_SHARE", "占全场请求量 > 30%",
                _options.RequestSharePoints, $"{input.RequestShareOfFarm:P1}", $">{_options.RequestShareThreshold:P0}", ScoreCategory.Traffic));
        if (input.ApiRequestInTop10Percent)
            reasons.Add(new ScoreReason("API_TOP10", "API 请求量进入 Top 10%",
                _options.ApiTop10Points, "Top10%", "Top10%", ScoreCategory.Traffic));

        // —— 慢请求 ——
        if (input.SlowRequestShareOfFarm > _options.SlowRequestShareThreshold)
            reasons.Add(new ScoreReason("SLOW_SHARE", "占全场慢请求 > 30%",
                _options.SlowRequestSharePoints, $"{input.SlowRequestShareOfFarm:P1}", $">{_options.SlowRequestShareThreshold:P0}", ScoreCategory.SlowRequest));
        if (input.ApiP95AboveFarmAvg2x)
            reasons.Add(new ScoreReason("API_P95_2X", "API P95 高于全场平均 2 倍",
                _options.ApiP95Points, "≥2x", "2x", ScoreCategory.SlowRequest));

        // —— SQL 压力 ——
        if (input.ContentDbBlockingPersistent)
            reasons.Add(new ScoreReason("DB_BLOCKING", "所属 Content DB 阻塞持续出现",
                _options.BlockingPoints, "持续阻塞", "持续出现", ScoreCategory.SqlPressure));
        if (input.ContentDbIoRedAlert)
            reasons.Add(new ScoreReason("DB_IO_RED", "所属 Content DB I/O 红色预警",
                _options.IoRedPoints, "I/O 红色", "红色预警", ScoreCategory.SqlPressure));

        // —— 运维窗口 ——
        if (input.BackupExceedsRto)
            reasons.Add(new ScoreReason("BACKUP_RTO", "备份或恢复窗口超过 RTO",
                _options.BackupRtoPoints, "超 RTO", "RTO", ScoreCategory.Operation));

        // —— 治理复杂度 ——
        if (input.VersionRatio > _options.VersionRatioThreshold)
            reasons.Add(new ScoreReason("VERSION_HIGH", "版本占比 > 30%",
                _options.VersionPoints, $"{input.VersionRatio:P1}", $">{_options.VersionRatioThreshold:P0}", ScoreCategory.Governance));
        if (input.UniquePermissionExcessive)
            reasons.Add(new ScoreReason("PERMISSION_HIGH", "唯一权限数量过多",
                _options.UniquePermissionPoints, "过多", "阈值", ScoreCategory.Governance));
        if (input.ColdData180dRatio > _options.ColdDataRatioThreshold)
            reasons.Add(new ScoreReason("COLD_DATA", "180 天未访问内容占比 > 50%",
                _options.ColdDataPoints, $"{input.ColdData180dRatio:P1}", $">{_options.ColdDataRatioThreshold:P0}", ScoreCategory.Governance));

        // —— 分项与总分 ——
        result.CapacityScore = SumOf(reasons, ScoreCategory.Capacity);
        result.GrowthScore = SumOf(reasons, ScoreCategory.Growth);
        result.TrafficScore = SumOf(reasons, ScoreCategory.Traffic);
        result.SlowRequestScore = SumOf(reasons, ScoreCategory.SlowRequest);
        result.SqlPressureScore = SumOf(reasons, ScoreCategory.SqlPressure);
        result.OperationScore = SumOf(reasons, ScoreCategory.Operation);
        result.GovernanceScore = SumOf(reasons, ScoreCategory.Governance);

        var total = reasons.Sum(r => r.Points);
        result.TotalScore = Math.Max(0, total); // 总分不为负

        // —— 建议（消歧规则4：主建议为最高优先级动作，次级治理建议另列）——
        var decision = _recommendationEngine.Decide(result, input);
        result.Recommendation = decision.Primary;
        result.RecommendationLabel = decision.Label;
        result.RecommendationReason = decision.Reason;
        result.SecondaryActions = decision.SecondaryActions;

        result.ReasonJson = JsonSerializer.Serialize(reasons, JsonOptions);
        return result;
    }

    private static double SumOf(IEnumerable<ScoreReason> reasons, ScoreCategory category)
        => reasons.Where(r => r.Category == category).Sum(r => r.Points);

    private static double ToGb(long bytes) => (double)bytes / ScoringOptions.GB;
}
