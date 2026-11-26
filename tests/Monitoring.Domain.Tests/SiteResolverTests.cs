using Monitoring.Domain.Collection;
using Monitoring.Domain.Models;

namespace Monitoring.Domain.Tests;

public class SiteResolverTests
{
    private static SiteResolver BuildResolver() => new(new[]
    {
        new SiteCollectionRef { SiteCollectionId = 1, Host = "sp.contoso.local", Path = "/", WebApplicationId = 10 },
        new SiteCollectionRef { SiteCollectionId = 2, Host = "sp.contoso.local", Path = "/sites", WebApplicationId = 10 },
        new SiteCollectionRef { SiteCollectionId = 3, Host = "sp.contoso.local", Path = "/sites/finance", WebApplicationId = 10 },
        new SiteCollectionRef { SiteCollectionId = 4, Host = "sp.contoso.local", Path = "/sites/financial", WebApplicationId = 10 },
        new SiteCollectionRef { SiteCollectionId = 5, Host = "team.contoso.local", Path = "/", WebApplicationId = 20 },
    });

    [Fact]
    public void Resolve_UsesLongestPrefixMatch()
    {
        var r = BuildResolver();
        // 命中 /sites/finance（最长前缀），而非 /sites 或根
        Assert.Equal(3, r.Resolve("sp.contoso.local", "/sites/finance/sub1/doc.aspx"));
    }

    [Fact]
    public void Resolve_RespectsPathBoundary()
    {
        var r = BuildResolver();
        // /sites/financial 不应被 /sites/finance 误匹配
        Assert.Equal(4, r.Resolve("sp.contoso.local", "/sites/financial/Pages/x.aspx"));
        Assert.Equal(3, r.Resolve("sp.contoso.local", "/sites/finance"));
    }

    [Fact]
    public void Resolve_FallsBackToShorterPrefix()
    {
        var r = BuildResolver();
        Assert.Equal(2, r.Resolve("sp.contoso.local", "/sites/hr/default.aspx"));
        Assert.Equal(1, r.Resolve("sp.contoso.local", "/other/default.aspx"));
    }

    [Fact]
    public void Resolve_DifferentHost_IsolatesMatch()
    {
        var r = BuildResolver();
        Assert.Equal(5, r.Resolve("team.contoso.local", "/anything"));
        // 现场修复（2026-09-22）：未知 host 不再一律 NULL —— 站点路径在农场内唯一，
        // 按最长路径前缀兜底归属（IP / 改名 AAM 访问时 cs-host 与登记 Host 不同，原来全丢）
        Assert.Equal(3, r.Resolve("unknown.contoso.local", "/sites/finance"));
        // 兜底不会命中"根站点"：未登记 host 的任意路径不能被算到根站点上
        Assert.Null(r.Resolve("unknown.contoso.local", "/other/default.aspx"));
    }

    [Fact]
    public void Resolve_UnknownHost_FallsBackToLongestPathPrefix()
    {
        var r = BuildResolver();
        Assert.Equal(3, r.Resolve("192.0.2.3", "/sites/finance/sub1/doc.aspx"));   // 不是 /sites
        Assert.Equal(4, r.Resolve("192.0.2.3", "/sites/financial/x.aspx"));        // 边界不误配
        Assert.Equal(2, r.Resolve("192.0.2.24", "/sites/hr/default.aspx"));             // 回退到 /sites
    }

    [Fact]
    public void Resolve_UnknownHost_AmbiguousSameLengthPath_ReturnsNull()
    {
        // 两个 Web 应用里都有 /sites/finance → 兜底无法判定归属，必须返回 null（不乱归属）
        var r = new SiteResolver(new[]
        {
            new SiteCollectionRef { SiteCollectionId = 1, Host = "a.local", Path = "/sites/finance", WebApplicationId = 10 },
            new SiteCollectionRef { SiteCollectionId = 2, Host = "b.local", Path = "/sites/finance", WebApplicationId = 20 },
        });
        Assert.Null(r.Resolve("unknown.local", "/sites/finance/x.aspx"));
        Assert.Equal(1, r.Resolve("a.local", "/sites/finance/x.aspx"));   // host 命中时照旧
    }

    [Fact]
    public void Resolve_IgnoresHostPortAndCase()
    {
        var r = BuildResolver();
        Assert.Equal(3, r.Resolve("SP.CONTOSO.LOCAL:443", "/sites/finance/x"));
    }

    [Fact]
    public void ResolveInto_SetsSiteAndWebApplication()
    {
        var r = BuildResolver();
        var record = new IisLogRecord { Host = "sp.contoso.local", UriStem = "/sites/finance/x.aspx" };
        r.ResolveInto(record);
        Assert.Equal(3, record.SiteCollectionId);
        Assert.Equal(10, record.WebApplicationId);
    }

    [Theory]
    [InlineData("/sites/finance", "/sites/finance", true)]
    [InlineData("/sites/finance/x", "/sites/finance", true)]
    [InlineData("/sites/financial", "/sites/finance", false)]
    [InlineData("/anything", "/", true)]
    public void IsUnder_HandlesBoundaries(string requestPath, string sitePath, bool expected)
    {
        Assert.Equal(expected, SiteResolver.IsUnder(requestPath, sitePath));
    }
}
