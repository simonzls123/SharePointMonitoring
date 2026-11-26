using Archive.Core.Open;
using Xunit.Abstractions;

namespace Archive.Core.Tests;

/// <summary>
/// PRD v3 R8/R11/A16：只读代理的"请求用户"解析。
/// 现场事故：HttpModule 跑在 BeginRequest，HttpContext.User 恒为空 → 转发给中心的请求不带 X-User →
/// 中心按设计 401（浏览器/WebDAV 都打不开归档文档）。必须退回 IIS 级 LogonUserIdentity，并把 IUSR 视为匿名。
/// </summary>
public class OnlineOpenIdentityTests
{
    private readonly ITestOutputHelper _output;
    public OnlineOpenIdentityTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public void PrefersContextUser_WhenPresent()
        => Assert.Equal("CONTOSO\\svc-monitoring", OnlineOpenIdentity.Resolve("CONTOSO\\svc-monitoring", "INSIGHT\\fallback"));

    [Fact]
    public void FallsBackToIisLogonUser_WhenContextUserEmpty()
    {
        // 现场场景：BeginRequest 阶段 HttpContext.User == null，但 IIS 已经认证出域名账号
        Assert.Equal("CONTOSO\\svc-monitoring", OnlineOpenIdentity.Resolve(null, "CONTOSO\\svc-monitoring"));
        Assert.Equal("CONTOSO\\svc-monitoring", OnlineOpenIdentity.Resolve("   ", "CONTOSO\\svc-monitoring"));
    }

    [Fact]
    public void AnonymousIdentities_AreTreatedAsUnauthenticated()
    {
        Assert.Null(OnlineOpenIdentity.Resolve(null, "NT AUTHORITY\\IUSR"));
        Assert.Null(OnlineOpenIdentity.Resolve(null, "IUSR"));
        Assert.Null(OnlineOpenIdentity.Resolve("NT AUTHORITY\\ANONYMOUS LOGON", null));
        Assert.Null(OnlineOpenIdentity.Resolve(null, null));
        _output.WriteLine("匿名判定覆盖：IUSR / ANONYMOUS / 空");
    }

    [Fact]
    public void ContextUser_Anonymous_FallsBackToIisUser()
    {
        // 某些管道里 HttpContext.User 是匿名占位，IIS 身份才是真账号
        Assert.Equal("INSIGHT\\svc-archive", OnlineOpenIdentity.Resolve("NT AUTHORITY\\IUSR", "INSIGHT\\svc-archive"));
    }
}
