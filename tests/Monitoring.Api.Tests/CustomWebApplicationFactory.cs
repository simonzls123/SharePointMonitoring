using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Monitoring.Api.Tests;

/// <summary>
/// 集成测试宿主工厂。每个实例使用独立的真实 SQL Server 测试库（SPM_Test_&lt;guid&gt;），
/// 启动时 AutoMigrate=true 自动应用 sql/01-28 全量迁移并 seed 演示数据，Dispose 时 DROP 数据库。
/// </summary>
public sealed class CustomWebApplicationFactory : WebApplicationFactory<global::Program>
{
    private readonly string _dbName;
    private readonly string _spRoot;
    private readonly string _storeRoot;

    public CustomWebApplicationFactory()
    {
        var id = Guid.NewGuid().ToString("N");
        _dbName = $"SPM_Test_{id}";
        TestSqlServer.CreateDatabase(_dbName);
        _spRoot = Path.Combine(Path.GetTempPath(), $"apisp_{id}");
        _storeRoot = Path.Combine(Path.GetTempPath(), $"apistore_{id}");
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.UseSetting("Monitoring:ConnectionString", TestSqlServer.ConnectionString(_dbName));
        builder.UseSetting("Monitoring:Provider", "sqlserver");
        // 真实 SQL Server：启动时用 SchemaMigrator 应用 sql/01-28（GO 分批 + 历史表幂等）。
        builder.UseSetting("Monitoring:AutoMigrate", "true");
        builder.UseSetting("Monitoring:SeedDemo", "true");
        // HTTP 摄取（老路）功能路径的专项集成测试需要显式开启；"默认关闭"行为由
        // Ingest_WhenMonitoringAgentHttpDataPlaneIsDisabled_ReturnsGone 单独覆盖（R0-5）。
        builder.UseSetting("Monitoring:HttpMonitoringAgentIngestEnabled", "true");
        // 集成测试宿主是 TestServer，不支持 Negotiate（Windows 协商）认证所需的
        // IConnectionItemsFeature，不关掉会让所有走到认证中间件的接口直接 500
        // （2026-09-23：Archive*/Api* 一大片集成测试因此"全红"）。身份照旧走 X-User/X-Role 头。
        builder.UseSetting("Monitoring:DisableNegotiateAuth", "true");
        builder.UseSetting("Archive:SharePointRoot", _spRoot);
        builder.UseSetting("Archive:StorageRoot", _storeRoot);
        // 归档/还原默认**只由服务器上的 Agent 执行**（中心进程内执行是演示/验收用的显式开关）。
        // 集成测试没有真实 Agent，必须显式打开，否则相关用例会以
        //   code=CenterGatewayUnavailable（中心未配置 SharePoint 访问通道）
        // 失败 —— 2026-09-23 实测 ArchiveFlowApiTests 两个用例就是这么红的。
        builder.UseSetting("Archive:AllowInProcessJobExecution", "true");
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        TestSqlServer.DropDatabase(_dbName);
        try { if (Directory.Exists(_spRoot)) Directory.Delete(_spRoot, true); } catch { }
        try { if (Directory.Exists(_storeRoot)) Directory.Delete(_storeRoot, true); } catch { }
    }
}
