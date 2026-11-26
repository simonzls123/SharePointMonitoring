using Monitoring.Domain.Enums;
using Monitoring.Domain.Models;

namespace Monitoring.Domain.Scoring;

/// <summary>
/// 部署建议生成引擎。对应设计文档 12.3「建议输出」与 12.4「建议生成逻辑」。
/// 结合分数区间（严重程度/优先级）与分项主导（拆分类型）输出主建议，
/// 并按消歧规则4列出次级治理建议；按消歧规则3，高容量风险不被冷数据完全掩盖。
/// </summary>
public sealed class RecommendationEngine
{
    private const double CapacityHeavyThreshold = 50; // 容量+运维显著
    private const double TrafficHeavyThreshold = 35;  // 访问+慢请求显著
    private const double SqlHeavyThreshold = 20;       // SQL 压力显著

    private static readonly IReadOnlyDictionary<RecommendationType, string> Labels =
        new Dictionary<RecommendationType, string>
        {
            [RecommendationType.Keep] = "保持现状",
            [RecommendationType.Govern] = "需要治理",
            [RecommendationType.ArchiveColdData] = "优先归档冷数据",
            [RecommendationType.GovernVersion] = "治理版本策略",
            [RecommendationType.PlanSplitContentDb] = "规划独立 Content DB",
            [RecommendationType.EvaluateIsolateWebApp] = "评估独立 Web Application/App Pool",
            [RecommendationType.HighPrioritySplit] = "高优先级拆分",
        };

    private static readonly IReadOnlyDictionary<RecommendationType, string> Reasons =
        new Dictionary<RecommendationType, string>
        {
            [RecommendationType.Keep] = "保持现状，持续监控。各项指标在正常范围内。",
            [RecommendationType.Govern] = "需要治理：优先清理版本、归档冷数据、优化权限与列表。",
            [RecommendationType.ArchiveColdData] = "建议优先归档冷数据。原因：容量大但访问低，直接拆分不一定解决根因，应先降低存储和备份负担。",
            [RecommendationType.GovernVersion] = "建议治理版本策略。原因：容量增长主要来自历史版本，建议调整版本保留策略并执行清理。",
            [RecommendationType.PlanSplitContentDb] = "建议规划独立 Content DB。原因：Site 容量大、增长快或所在内容库压力高，可能影响备份、恢复与容量扩展。",
            [RecommendationType.EvaluateIsolateWebApp] = "建议评估独立 Web Application 或独立 App Pool。原因：访问压力集中在 Web 层，数据库压力不明显，优先隔离 IIS 应用承载。",
            [RecommendationType.HighPrioritySplit] = "建议高优先级拆分：优先规划迁移到独立 Content DB，并评估独立 Web Application 或 App Pool。原因：容量、增长、访问与慢请求等多项风险集中。",
        };

    private readonly ScoringOptions _options;

    public RecommendationEngine(ScoringOptions? options = null) => _options = options ?? ScoringOptions.Default;

    public static string LabelOf(RecommendationType type) => Labels.TryGetValue(type, out var l) ? l : type.ToString();

    public RecommendationDecision Decide(SiteScoreResult result, SiteScoreInput input)
    {
        var total = result.TotalScore;
        var coldHigh = input.ColdData180dRatio > _options.ColdDataRatioThreshold;
        var versionHigh = input.VersionRatio > _options.VersionRatioThreshold;
        var capacityHeavy = result.CapacityScore + result.OperationScore >= CapacityHeavyThreshold;
        var trafficHeavy = result.TrafficScore + result.SlowRequestScore >= TrafficHeavyThreshold;
        var sqlHeavy = result.SqlPressureScore >= SqlHeavyThreshold;

        RecommendationType primary;

        if (total <= _options.KeepMax)
        {
            primary = RecommendationType.Keep;
        }
        else if (total <= _options.GovernMax)
        {
            // 治理区间：冷数据/版本主导调整方向
            primary = coldHigh ? RecommendationType.ArchiveColdData
                : versionHigh ? RecommendationType.GovernVersion
                : RecommendationType.Govern;
        }
        else
        {
            // 拆分区间（>60）
            // 消歧规则3：冷数据高时优先归档，但当容量风险重且总分进入高优先级区间时不被掩盖
            var coldDominatesOverCapacity = coldHigh && !sqlHeavy && !(capacityHeavy && total > _options.PlanSplitMax);

            if (coldDominatesOverCapacity)
                primary = RecommendationType.ArchiveColdData;
            else if (trafficHeavy && !sqlHeavy && !capacityHeavy)
                primary = RecommendationType.EvaluateIsolateWebApp;
            else if (total > _options.PlanSplitMax)
                primary = RecommendationType.HighPrioritySplit;
            else
                primary = RecommendationType.PlanSplitContentDb;
        }

        var secondary = CollectSecondaryActions(primary, result, input, coldHigh, versionHigh, trafficHeavy, sqlHeavy);
        return new RecommendationDecision(primary, Labels[primary], Reasons[primary], secondary);
    }

    private List<string> CollectSecondaryActions(
        RecommendationType primary, SiteScoreResult result, SiteScoreInput input,
        bool coldHigh, bool versionHigh, bool trafficHeavy, bool sqlHeavy)
    {
        var actions = new List<string>();

        if (versionHigh && primary != RecommendationType.GovernVersion)
            actions.Add("调整版本保留策略并清理历史版本。");
        if (coldHigh && primary != RecommendationType.ArchiveColdData)
            actions.Add("归档 180 天未访问冷数据，降低存储与备份压力。");
        if (sqlHeavy)
            actions.Add("联动 DBA 分析所属 Content DB 阻塞链与 I/O，必要时拆分 Content DB 并优化 SQL。");
        if (trafficHeavy && primary != RecommendationType.EvaluateIsolateWebApp && primary != RecommendationType.HighPrioritySplit)
            actions.Add("评估将该 Site 独立 Web Application 或 App Pool。");
        if (input.UniquePermissionExcessive)
            actions.Add("梳理唯一权限，降低权限复杂度。");
        if (input.BackupExceedsRto)
            actions.Add("确认业务窗口，拆分后连续观察备份与恢复窗口变化。");

        return actions;
    }
}
