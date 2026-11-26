using Archive.Core.Open;

namespace Archive.Core.Tests;

/// <summary>
/// PRD v3 R8：只读在线打开"请求处理逻辑"（HttpModule 的决策部分）。
/// 覆盖范围判定、放行、只读代理、写拒绝、DAV 能力、失败降级与解析缓存。
/// </summary>
public class OnlineOpenModuleTests
{
    private const string Site = "https://sp.local/sites/A";
    private static readonly string DocUrl = "/sites/A/Shared Documents/report.docx";

    private sealed class FakeResolver : IOnlineOpenResolver
    {
        public Dictionary<string, OnlineOpenTarget?> Map { get; } = new(StringComparer.OrdinalIgnoreCase);
        public int Calls { get; private set; }
        public Exception? Throw { get; set; }

        public Task<OnlineOpenTarget?> ResolveAsync(string? siteUrl, string url, CancellationToken ct = default)
        {
            Calls++;
            if (Throw != null) throw Throw;
            Map.TryGetValue(url, out var t);
            return Task.FromResult(t);
        }
    }

    private sealed class FakeSink : IOnlineOpenSink
    {
        public string? DeniedReason { get; private set; }
        public OnlineOpenTarget? Served { get; private set; }
        public bool? ServedHeadOnly { get; private set; }
        public bool OptionsServed { get; private set; }
        public OnlineOpenTarget? PropsServed { get; private set; }

        public OnlineOpenTarget? DeniedTarget { get; private set; }
        public void DenyWrite(OnlineOpenTarget? target, string reason) { DeniedTarget = target; DeniedReason = reason; }
        public Task ServeArchivedAsync(OnlineOpenTarget target, bool headOnly, CancellationToken ct = default)
        { Served = target; ServedHeadOnly = headOnly; return Task.CompletedTask; }
        public void ServeOptions() => OptionsServed = true;
        public void ServeReadOnlyProperties(OnlineOpenTarget target) => PropsServed = target;
        public OnlineOpenTarget? Redirected { get; private set; }
        public Task RedirectToPreviewAsync(OnlineOpenTarget target, CancellationToken ct = default)
        { Redirected = target; return Task.CompletedTask; }
        public int Challenges { get; private set; }
        public void ChallengeWindowsAuth() => Challenges++;
    }

    private static OnlineOpenTarget Target() => new()
    { ArchiveId = "ARC-1", FileName = "report.docx", Length = 1234, Sha256 = "abc" };

    private static (OnlineOpenModule Module, FakeResolver Resolver, FakeSink Sink) Build(OnlineOpenOptions? options = null)
    {
        var resolver = new FakeResolver();
        var sink = new FakeSink();
        var module = new OnlineOpenModule(resolver, sink,
            options ?? new OnlineOpenOptions { SitePaths = new[] { "/sites/A" }, ResolveCacheSeconds = 0 });
        return (module, resolver, sink);
    }

    private static OnlineOpenRequest Req(string method, string? url = null)
        => new() { Method = method, Url = url ?? DocUrl, SiteUrl = Site, User = "domain\\u1" };

    [Fact]
    public async Task OutOfScope_IsNotHandled_AndResolverNotCalled()
    {
        var (module, resolver, _) = Build();
        Assert.False(await module.HandleAsync(Req("GET", "/sites/B/other.docx")));
        Assert.Equal(0, resolver.Calls);
    }

    [Fact]
    public async Task RootSitePath_ScopesWholeWebApplication()
    {
        var (module, _, _) = Build(new OnlineOpenOptions { SitePaths = new[] { "/" } });
        Assert.False(await module.HandleAsync(Req("GET", "/anything/at/all.txt")));   // 未归档 → 放行
    }

    [Fact]
    public async Task NotArchived_PassesThrough()
    {
        var (module, resolver, sink) = Build();
        Assert.False(await module.HandleAsync(Req("GET")));
        Assert.Equal(1, resolver.Calls);
        Assert.Null(sink.Served);
        Assert.Null(sink.DeniedReason);
    }

    [Fact]
    public async Task Get_Archived_ServesArchivedContent()
    {
        var (module, resolver, sink) = Build();
        resolver.Map[DocUrl] = Target();

        Assert.True(await module.HandleAsync(Req("GET")));
        Assert.Equal("ARC-1", sink.Served!.ArchiveId);
        Assert.False(sink.ServedHeadOnly);
    }

    [Fact]
    public async Task Head_Archived_ServesHeadersOnly()
    {
        var (module, resolver, sink) = Build();
        resolver.Map[DocUrl] = Target();

        Assert.True(await module.HandleAsync(Req("HEAD")));
        Assert.True(sink.ServedHeadOnly);
    }

    /// <summary>
    /// 现场 2026-09-20：认证用户在浏览器里点占位 → 不发字节、302 到归档中心在线预览（查看器）。
    /// </summary>
    [Fact]
    public async Task BrowserNavigation_Authenticated_RedirectsToPreview()
    {
        var (module, resolver, sink) = Build();
        resolver.Map[DocUrl] = Target();
        var req = Req("GET");
        req.WantsHtmlPage = true;

        Assert.True(await module.HandleAsync(req));
        Assert.Equal("ARC-1", sink.Redirected!.ArchiveId);
        Assert.Null(sink.Served);          // 不能同时把归档字节吐给浏览器
    }

    /// <summary>
    /// 匿名（未认证）读请求：必须由本模块直接发标准 Windows 质询（401 + Negotiate/NTLM），
    /// 客户端带凭据重试后才跳预览。
    /// 反例（现场事故 2026-09-21）：把中心的 401 原样透传时，WebDAV 重定向器/Word **不会**重试，
    /// 表现为"输入账号密码后仍提示无权限 / Word 卡在登录框"，所以不能走代理再透传。
    /// </summary>
    [Theory]
    [InlineData("GET")]
    [InlineData("HEAD")]
    [InlineData("PROPFIND")]
    public async Task Anonymous_ReadRequest_ChallengesWindowsAuth(string method)
    {
        var (module, resolver, sink) = Build();
        resolver.Map[DocUrl] = Target();
        var req = Req(method);
        req.WantsHtmlPage = method == "GET";
        req.User = null;

        Assert.True(await module.HandleAsync(req));
        Assert.Equal(1, sink.Challenges);
        Assert.Null(sink.Redirected);   // 不能给匿名请求跳预览
        Assert.Null(sink.Served);       // 也不能把归档字节给匿名请求
    }

    /// <summary>匿名写请求仍然直接 403（不提示输入凭据去改只读文档）。</summary>
    [Fact]
    public async Task Anonymous_WriteRequest_IsDeniedWithReadOnlyReason()
    {
        var (module, resolver, sink) = Build();
        resolver.Map[DocUrl] = Target();
        var req = Req("PUT");
        req.User = null;

        Assert.True(await module.HandleAsync(req));
        Assert.Equal(0, sink.Challenges);
        Assert.NotNull(sink.DeniedReason);
    }

    [Theory]
    [InlineData("PUT")]
    [InlineData("DELETE")]
    [InlineData("PROPPATCH")]
    [InlineData("MKCOL")]
    [InlineData("LOCK")]
    [InlineData("MOVE")]
    public async Task WriteMethods_AreDeniedWithReason(string method)
    {
        var (module, resolver, sink) = Build();
        resolver.Map[DocUrl] = Target();

        Assert.True(await module.HandleAsync(Req(method)));
        Assert.NotNull(sink.DeniedReason);
        Assert.Contains(method, sink.DeniedReason);
        Assert.Null(sink.Served);
        Assert.Equal("ARC-1", sink.DeniedTarget!.ArchiveId);   // 审计需要真实 archiveId
    }

    [Fact]
    public async Task Options_Archived_AdvertisesDavWithoutLock()
    {
        var (module, resolver, sink) = Build();
        resolver.Map[DocUrl] = Target();

        Assert.True(await module.HandleAsync(Req("OPTIONS")));
        Assert.True(sink.OptionsServed);
        Assert.False(ArchiveOpenRouter.Decide("OPTIONS", true).LockAdvertised);
    }

    [Fact]
    public async Task Propfind_Archived_ReturnsReadOnlyProperties()
    {
        var (module, resolver, sink) = Build();
        resolver.Map[DocUrl] = Target();

        Assert.True(await module.HandleAsync(Req("PROPFIND")));
        Assert.Equal("ARC-1", sink.PropsServed!.ArchiveId);
    }

    /// <summary>
    /// 现场事故复现（2026-09-19）：模块指向的中心停服时，若"全部放行"，WebDAV 可以直接覆盖归档文档
    /// （实测：PUT 成功、GET 拿到占位内容）。因此默认必须是"写拒绝、读放行"。
    /// </summary>
    [Fact]
    public async Task ResolverFailure_Default_DeniesWrites_ButPassesReads()
    {
        var (module, resolver, sink) = Build();
        resolver.Map[DocUrl] = Target();
        resolver.Throw = new TimeoutException("中心不可达");

        // 写动词：拒绝并留头（安全优先）
        Assert.True(await module.HandleAsync(Req("PUT")));
        Assert.Contains("不可用", sink.DeniedReason);
        Assert.True(await module.HandleAsync(Req("DELETE")));
        Assert.True(await module.HandleAsync(Req("PROPPATCH")));
        Assert.True(await module.HandleAsync(Req("LOCK")));

        // 读动词 / 能力查询：放行（SharePoint 返回占位内容，属可见降级，不破坏数据）
        Assert.False(await module.HandleAsync(Req("GET")));
        Assert.False(await module.HandleAsync(Req("HEAD")));
        Assert.False(await module.HandleAsync(Req("OPTIONS")));
        Assert.False(await module.HandleAsync(Req("PROPFIND")));
    }

    [Fact]
    public async Task ResolverFailure_FailsOpenEntirely_WhenExplicitlyConfigured()
    {
        var (module, resolver, sink) = Build(new OnlineOpenOptions
        { SitePaths = new[] { "/sites/A" }, ResolveCacheSeconds = 0, FailOpenWhenCenterUnavailable = true });
        resolver.Throw = new TimeoutException("中心不可达");

        Assert.False(await module.HandleAsync(Req("PUT")));     // 旧行为：可用性优先，全部放行
        Assert.Null(sink.DeniedReason);
    }

    [Fact]
    public async Task ResolverFailure_FailsClosed_WhenConfigured()
    {
        var (module, resolver, sink) = Build(new OnlineOpenOptions
        { SitePaths = new[] { "/sites/A" }, ResolveCacheSeconds = 0, FailOpenWhenCenterUnavailable = false });
        resolver.Throw = new TimeoutException("中心不可达");

        Assert.True(await module.HandleAsync(Req("PUT")));
        Assert.Contains("不可用", sink.DeniedReason);
    }

    [Fact]
    public async Task ResolveCache_ReducesResolverCalls()
    {
        var (module, resolver, sink) = Build(new OnlineOpenOptions { SitePaths = new[] { "/sites/A" }, ResolveCacheSeconds = 30 });
        resolver.Map[DocUrl] = Target();

        Assert.True(await module.HandleAsync(Req("GET")));
        Assert.True(await module.HandleAsync(Req("GET")));
        Assert.Equal(1, resolver.Calls);
        Assert.NotNull(sink.Served);
    }
}
