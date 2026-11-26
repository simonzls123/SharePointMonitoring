using Monitoring.Domain.Enums;
using Monitoring.Domain.Models;
using Monitoring.Domain.Scoring;

namespace Monitoring.Domain.Tests;

public class SiteRiskScorerTests
{
    private const long GB = 1024L * 1024 * 1024;
    private readonly SiteRiskScorer _scorer = new();

    [Fact]
    public void Score_FinanceScenario_HighPrioritySplit()
    {
        // 对应 PRD 16.1 / 10.2 的 /sites/finance 高风险场景
        var input = new SiteScoreInput
        {
            SiteCollectionId = 1,
            SiteUrl = "/sites/finance",
            SiteStorageBytes = 126 * GB,        // >80GB  +15
            SiteGrowth30dBytes = 22 * GB,       // >20GB  +20
            SiteShareOfContentDb = 0.61,        // >50%   +20
            ContentDbSizeBytes = 206 * GB,      // >200GB +35
            RequestShareOfFarm = 0.34,          // >30%   +20
            SlowRequestShareOfFarm = 0.41,      // >30%   +20
            ContentDbBlockingPersistent = true  // 阻塞    +20
        };

        var r = _scorer.Score(input);

        Assert.Equal(150, r.TotalScore);
        Assert.Equal(70, r.CapacityScore);     // 15 + 20 + 35
        Assert.Equal(20, r.GrowthScore);
        Assert.Equal(20, r.TrafficScore);
        Assert.Equal(20, r.SlowRequestScore);
        Assert.Equal(20, r.SqlPressureScore);
        Assert.Equal(RecommendationType.HighPrioritySplit, r.Recommendation);
        Assert.Contains(r.Reasons, x => x.Code == "SITE_CAP_YELLOW");
        Assert.Contains(r.Reasons, x => x.Code == "DB_CAP_RED");
        Assert.Contains(r.Reasons, x => x.Code == "DB_BLOCKING");
        Assert.Contains("\"Code\"", r.ReasonJson); // reason_json 可追溯
    }

    [Fact]
    public void Score_TieredThreshold_TakesHighestOnly()
    {
        // 消歧规则1：Site 容量 180GB 只计 >150GB(+30)，不叠加 >80GB(+15)
        var input = new SiteScoreInput { SiteStorageBytes = 180 * GB };
        var r = _scorer.Score(input);

        Assert.Single(r.Reasons);
        Assert.Equal("SITE_CAP_RED", r.Reasons[0].Code);
        Assert.Equal(30, r.CapacityScore);
    }

    [Fact]
    public void Score_ContentDbTier_TakesHighestOnly()
    {
        // 消歧规则2：Content DB 210GB 只计 >200GB(+35)，不叠加 >160GB(+20)
        var input = new SiteScoreInput { ContentDbSizeBytes = 210 * GB };
        var r = _scorer.Score(input);

        Assert.Single(r.Reasons);
        Assert.Equal("DB_CAP_RED", r.Reasons[0].Code);
    }

    [Fact]
    public void Score_ColdDataInGovernRange_RecommendsArchive()
    {
        var input = new SiteScoreInput
        {
            SiteStorageBytes = 160 * GB,   // +30
            SiteGrowth30dBytes = 25 * GB,  // +20
            ColdData180dRatio = 0.6        // -10
        };
        var r = _scorer.Score(input);

        Assert.Equal(40, r.TotalScore);    // 30 + 20 - 10
        Assert.Equal(RecommendationType.ArchiveColdData, r.Recommendation);
    }

    [Fact]
    public void Score_HighCapacityWithColdData_NotMaskedBySplit()
    {
        // 消歧规则3：高容量风险不被冷数据完全掩盖，高分仍走拆分
        var input = new SiteScoreInput
        {
            SiteStorageBytes = 160 * GB,    // +30
            SiteShareOfContentDb = 0.6,     // +20
            ContentDbSizeBytes = 210 * GB,  // +35
            SiteGrowth30dBytes = 25 * GB,   // +20
            RequestShareOfFarm = 0.35,      // +20
            SlowRequestShareOfFarm = 0.35,  // +20
            ColdData180dRatio = 0.6         // -10
        };
        var r = _scorer.Score(input);

        Assert.True(r.TotalScore > 85);
        Assert.Equal(RecommendationType.HighPrioritySplit, r.Recommendation);
        // 冷数据归档作为次级建议保留
        Assert.Contains(r.SecondaryActions, a => a.Contains("冷数据"));
    }

    [Fact]
    public void Score_TrafficDominantLowSql_RecommendsIsolateWebApp()
    {
        var input = new SiteScoreInput
        {
            TrafficInTop10Percent = true,   // +15
            RequestShareOfFarm = 0.35,      // +20
            ApiRequestInTop10Percent = true,// +15
            SlowRequestShareOfFarm = 0.35   // +20
        };
        var r = _scorer.Score(input);

        Assert.Equal(70, r.TotalScore);
        Assert.Equal(RecommendationType.EvaluateIsolateWebApp, r.Recommendation);
    }

    [Fact]
    public void Score_CapacityDominant61to85_RecommendsPlanSplit()
    {
        var input = new SiteScoreInput
        {
            SiteStorageBytes = 160 * GB,  // +30
            SiteShareOfContentDb = 0.6,   // +20
            SiteGrowth30dBytes = 25 * GB  // +20
        };
        var r = _scorer.Score(input);

        Assert.Equal(70, r.TotalScore);
        Assert.Equal(RecommendationType.PlanSplitContentDb, r.Recommendation);
    }

    [Fact]
    public void Score_VersionHighInGovernRange_RecommendsGovernVersion()
    {
        var input = new SiteScoreInput
        {
            SiteStorageBytes = 160 * GB, // +30
            VersionRatio = 0.4           // +10
        };
        var r = _scorer.Score(input);

        Assert.Equal(40, r.TotalScore);
        Assert.Equal(RecommendationType.GovernVersion, r.Recommendation);
    }

    [Fact]
    public void Score_NormalSite_Keep()
    {
        var r = _scorer.Score(new SiteScoreInput { SiteStorageBytes = 10 * GB });
        Assert.Equal(0, r.TotalScore);
        Assert.Equal(RecommendationType.Keep, r.Recommendation);
        Assert.Empty(r.Reasons);
    }
}
