using Monitoring.Domain.Aggregation;
using Monitoring.Domain.Collection;
using Monitoring.Domain.Enums;
using Monitoring.Domain.Models;

namespace Monitoring.Domain.Tests;

/// <summary>Agent 侧增量聚合器：支持窗口关闭 flush，也支持高容量 Agent 按可靠字节批次 FlushAll。</summary>
public class IncrementalRequestAggregatorTests
{
    private static IisLogRecord Rec(DateTime t, RequestType type, int status, int ms, string? user)
        => new()
        {
            RequestTimeUtc = t, StatusCode = status, TimeTakenMs = ms, Username = user, SiteCollectionId = 7,
            Classification = new RequestClassification(type, RequestTag.None)
        };

    [Fact]
    public void FlushClosed_AccumulatesAcrossCalls_AndEmitsOnlyClosedWindows()
    {
        var agg = new IncrementalRequestAggregator(serverId: 9);
        var w = new DateTime(2026, 6, 1, 10, 0, 0, DateTimeKind.Utc); // 10:00 窗口

        // 第一次采集：窗口内 2 条
        agg.Add(Rec(w.AddSeconds(10), RequestType.Page, 200, 100, "a"));
        agg.Add(Rec(w.AddSeconds(70), RequestType.Page, 500, 200, "b"));
        // 当前时间仍在该窗口内 → 不 flush
        Assert.Empty(agg.FlushClosed(w.AddMinutes(2)));

        // 第二次采集：同窗口再加 1 条
        agg.Add(Rec(w.AddSeconds(200), RequestType.Page, 200, 300, "a")); // 同用户 a

        // 时间推进到下一个窗口 → 该窗口关闭，flush
        var flushed = agg.FlushClosed(w.AddMinutes(6));
        var s = Assert.Single(flushed);
        Assert.Equal(w, s.BucketStart);
        Assert.Equal(3, s.RequestCount);        // 跨两次采集累积
        Assert.Equal(1, s.Error5xxCount);
        Assert.Equal(2, s.UniqueUserCount);     // a、b 去重
        Assert.Equal(9, s.ServerId);

        // 已 flush 的窗口不再重复输出
        Assert.Empty(agg.FlushClosed(w.AddMinutes(10)));
    }

    [Fact]
    public void Add_401_NotCountedAs4xx()
    {
        var agg = new IncrementalRequestAggregator(serverId: 1);
        var w = new DateTime(2026, 6, 1, 10, 0, 0, DateTimeKind.Utc);
        agg.Add(Rec(w, RequestType.Page, 401, 10, "x")); // 握手噪声
        agg.Add(Rec(w, RequestType.Page, 404, 10, "y")); // 真 4xx
        var s = Assert.Single(agg.FlushClosed(w.AddMinutes(6)));
        Assert.Equal(1, s.Error4xxCount); // 仅 404 计入
    }

    [Fact]
    public void FlushAll_EmitsCurrentOpenWindowAsDurableFragment()
    {
        var agg = new IncrementalRequestAggregator(serverId: 9);
        var now = DateTime.UtcNow;
        agg.Add(Rec(now, RequestType.Page, 200, 15, "user"));

        var fragment = Assert.Single(agg.FlushAll());

        Assert.Equal(1, fragment.RequestCount);
        Assert.Equal(0, agg.PendingBucketCount);
        Assert.Empty(agg.FlushAll());
    }
}
