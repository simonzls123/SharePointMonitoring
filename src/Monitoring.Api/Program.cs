using System.Text.Encodings.Web;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Archive.Core.Abstractions;
using Archive.Core.SharePoint;
using Archive.Core.Storage;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Monitoring.Api.Services;
using Monitoring.Domain.Notifications;
using Monitoring.Domain.Availability;
using Monitoring.Domain.Rules;
using Monitoring.Domain.Scoring;
using Monitoring.Infrastructure;

// 防御性加固（仅 Windows 服务模式）：SCM 启动时 CWD 是 System32，显式锚定安装目录，
// 保证 appsettings.json 与 wwwroot（前端静态文件）从安装目录加载。
// 控制台/测试（WebApplicationFactory）不设 DOTNET_RUNNING_AS_SERVICE，保持默认 ContentRoot。
var runningAsService = Environment.GetEnvironmentVariable("DOTNET_RUNNING_AS_SERVICE") == "1";
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = runningAsService ? AppContext.BaseDirectory : null,
    WebRootPath = runningAsService ? Path.Combine(AppContext.BaseDirectory, "wwwroot") : null
});
builder.Services.AddWindowsService(options =>
{
    options.ServiceName = "SharePointMonitoring.Api";
});

builder.Services.AddControllers().AddJsonOptions(o =>
{
    // 保留中文可读，不转义非 ASCII
    o.JsonSerializerOptions.Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping;
    o.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter());
});

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new() { Title = "SharePoint 监测预警与分 Site 部署决策 API", Version = "v1" });
});

// 允许 Agent 以 gzip 压缩上传采集批次（降低跨服务器带宽与中心入口压力）
builder.Services.AddRequestDecompression();

// 请求体上限：Kestrel 默认 30MB。AddRequestDecompression 中间件用此上限卡【解压后】长度——
// ULS 批次是 nvarchar(max) 全栈文本，gzip 压得很小但解压后极易破 30MB → 中间件抛 BadHttpRequest → 400。
// 真实环境(2026-06-14)实测：大 ULS 批次稳定 400。调高上限（Monitoring:MaxRequestBodyMb，默认 256MB）。
var maxBodyMb = int.TryParse(builder.Configuration["Monitoring:MaxRequestBodyMb"], out var mb) ? mb : 256;
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = (long)maxBodyMb * 1024 * 1024);

// —— 数据库 ——（连接串支持 ${ENV} 占位，避免明文口令落配置文件）
var (conn, provider) = DependencyInjection.ResolveDb(builder.Configuration, builder.Environment.IsDevelopment());  // 中心永远只连 SQL Server
// SQL Server 命令超时（秒）：与 SharePoint 内容库共享的繁忙实例上，大批量采集 INSERT 易超 EF 默认 30s，
// 可经 Monitoring:CommandTimeoutSeconds 调整；默认 120s（与 Agent 上传超时一致）。
var cmdTimeout = int.TryParse(builder.Configuration["Monitoring:CommandTimeoutSeconds"], out var ctSec) ? ctSec : 120;
builder.Services.AddMonitoringInfrastructure(conn, provider, cmdTimeout);

// —— 健康检查（设计文档运维：平台自监控）——
// 区别于业务端点，/health 只探活数据库连通性，供外部探活/负载均衡判活。
builder.Services.AddHealthChecks()
    .AddDbContextCheck<MonitoringDbContext>("database");

// —— API 限流（防止失控 Agent 或重放打爆中心库）——
// 采集端点按 Agent Token（无则按 IP）分区限流；其余端点全局兜底限流。
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("ingest", httpContext =>
    {
        var key = httpContext.Request.Headers["X-Agent-Token"].ToString();
        if (string.IsNullOrEmpty(key)) key = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        return RateLimitPartition.GetFixedWindowLimiter(key, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = builder.Configuration.GetValue("Monitoring:RateLimit:IngestPerMinute", 240),
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0
        });
    });
    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(httpContext =>
    {
        var key = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        return RateLimitPartition.GetFixedWindowLimiter(key, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = builder.Configuration.GetValue("Monitoring:RateLimit:GlobalPerMinute", 1200),
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0
        });
    });
});

// —— Domain 引擎 ——
builder.Services.AddSingleton<SiteRiskScorer>();
builder.Services.AddSingleton<AlertRuleEngine>();

// —— 归档（演示用本地网关/存储；生产由 Archive.Agent 提供 SOM 实现）——
var spRoot = builder.Configuration["Archive:SharePointRoot"] ?? Path.Combine(AppContext.BaseDirectory, "archive-demo", "sp");
var storeRoot = builder.Configuration["Archive:StorageRoot"] ?? Path.Combine(AppContext.BaseDirectory, "archive-demo", "store");
builder.Services.AddSingleton<ISharePointGateway>(_ => new LocalFileSharePointGateway(spRoot));
// 存储单例：有效后端/根目录/容器 = DB 覆盖层（管理页可编辑） ?? 配置默认；密钥仅来自配置。
// 单例在首次执行归档任务时才解析，此时 DB 已就绪；改后端/根目录需重启 API 才会重建本单例（与管理页提示一致）。
builder.Services.AddSingleton<IArchiveStorage>(sp =>
{
    var cfg = builder.Configuration;
    string backend = cfg["Archive:Backend"] ?? "Local";
    string? root = cfg["Archive:StorageRoot"];
    string? container = cfg["Archive:AzureBlob:Container"];
    try
    {
        using var scope = sp.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MonitoringDbContext>();
        var ov = db.ArchiveStorageSettings.FirstOrDefault();
        if (ov != null)
        {
            if (!string.IsNullOrWhiteSpace(ov.Backend)) backend = ov.Backend!;
            if (!string.IsNullOrWhiteSpace(ov.StorageRoot)) root = ov.StorageRoot;
            if (!string.IsNullOrWhiteSpace(ov.AzureContainer)) container = ov.AzureContainer;
        }
    }
    catch { /* DB 未就绪时回退配置默认 */ }
    // StorageRootFallbacks：换过存储根目录时，老的归档文件还在旧根目录里，读的时候要能回退找到
    // （否则改一次根目录 = 历史归档全部 404，2026-09-22 现场实测）。
    return ArchiveStorageFactory.Create(backend, root ?? storeRoot, container ?? "sp-archive",
        cfg["Archive:AzureBlob:ConnectionString"], cfg["Archive:EncryptionKey"],
        ArchiveStorageFactory.ParseFallbackRoots(cfg["Archive:StorageRootFallbacks"]));
});
builder.Services.AddSingleton<IClock, SystemClock>();

// —— Api 服务 ——
builder.Services.AddScoped<AgentAuthService>();
builder.Services.AddScoped<AuditService>();
builder.Services.AddScoped<IngestService>();
builder.Services.AddScoped<FarmInventoryService>();
builder.Services.AddScoped<PlatformHealthService>();
builder.Services.AddScoped<DashboardService>();
builder.Services.AddScoped<AlertService>();
builder.Services.AddScoped<RuleService>();
builder.Services.AddScoped<ArchiveService>();
builder.Services.AddScoped<ArchiveSettingsService>();
// 归档文件"自己的预览"（2026-09-20）：票据服务 + Office→PDF 缓存转换器（未装 LibreOffice 时自动降级）
builder.Services.AddSingleton(sp => new ArchivePreviewService(
    builder.Configuration.GetValue<string>("Archive:PreviewSecret"),
    builder.Configuration.GetValue<string>("Archive:FarmId") ?? "SP2019-FARM-01",
    builder.Configuration.GetValue<string>("Monitoring:ConnectionString")));
builder.Services.AddSingleton<ArchivePreviewConverter>();
// 归档中心 ↔ 独立 DocPreview 服务（PRD v3.1）：本中心当业务系统，提供带票据的读流/写回 URL
builder.Services.Configure<DocPreviewOptions>(builder.Configuration.GetSection("DocPreview"));
builder.Services.AddHttpClient<ArchiveDocPreviewClient>(c =>
{
    c.Timeout = TimeSpan.FromSeconds(60);
    c.DefaultRequestHeaders.UserAgent.ParseAdd("ArchiveCenter-DocPreview/1.0");
});
builder.Services.AddScoped<NotificationSettingsService>();
builder.Services.AddScoped<AutoArchiveService>();
builder.Services.AddHostedService<AutoArchiveBackgroundService>(); // 自动归档后台定时器（按间隔对「自动归档」策略执行）
builder.Services.AddScoped<ReportService>();
builder.Services.AddScoped<CapacityReportService>();
builder.Services.AddSingleton<ReportExportService>();
builder.Services.AddScoped<MaintenanceService>();
builder.Services.AddScoped<AlertStatsService>();
builder.Services.AddScoped<SpAuditService>();
builder.Services.AddSingleton<AvailabilityProbeRunner>();

// 通知服务（设计文档 11）
var notifOpts = new NotificationOptions();
builder.Configuration.GetSection("Monitoring:Notification").Bind(notifOpts);
builder.Services.AddSingleton(notifOpts);
builder.Services.AddSingleton<IEmailSender, SmtpEmailSender>();
builder.Services.AddSingleton<NotificationService>();

// —— CORS：从配置读允许的看板源，未配置时回退为宽松（兼容本地开发）——
var allowedOrigins = builder.Configuration.GetSection("Monitoring:Cors:AllowedOrigins").Get<string[]>();
builder.Services.AddCors(o => o.AddDefaultPolicy(p =>
{
    if (allowedOrigins is { Length: > 0 })
        p.WithOrigins(allowedOrigins).AllowAnyHeader().AllowAnyMethod().AllowCredentials();
    else
        p.AllowAnyOrigin().AllowAnyHeader().AllowAnyMethod();
}));

// —— 集成 Windows 认证（Negotiate/NTLM）——
// 归档文件的"浏览器打开页"需要一个真实用户身份（审计 + 原文档库权限判定）。
// 旧实现只回 401 + WWW-Authenticate，但 Kestrel 没有认证处理器，浏览器会陷入反复弹账号密码；
// 启用 Negotiate 后，域内客户端自动带票，User.Identity.Name 就是 INSIGHT\xxx。
//
// 重要：**IIS in-process + IIS Windows 认证**时不能再注册 Negotiate ——
// 此时 IIS 自己就完成认证（ANCM 把身份交给应用），注册该处理器会直接抛：
//   "The Negotiate Authentication handler cannot be used on a server that directly supports Windows Authentication."
// 判定方式：in-process 托管的进程名是 w3wp；Kestrel/out-of-process 是自己的 exe 名。
var runningInProcessInIis = System.Diagnostics.Process.GetCurrentProcess().ProcessName
    .Equals("w3wp", StringComparison.OrdinalIgnoreCase);
// 现场事故（2026-09-23）：Negotiate 处理器只在真 Kestrel/IIS 上可用；
// 集成测试宿主（WebApplicationFactory → TestServer）没有 IConnectionItemsFeature，
// 任何走到认证中间件的请求都会 500：
//   NotSupportedException: Negotiate authentication requires a server that supports
//   IConnectionItemsFeature like Kestrel.
// 于是 Archive*/Api* 一大片集成测试**全红**（真回归被噪声淹没，测试等于没有）。
// 这里加一个显式开关：测试宿主设为 true 关闭 Negotiate（身份照旧走 X-User/X-Role 头），
// 生产（IIS in-process 或 Kestrel）行为完全不变。
var negotiateDisabled = builder.Configuration.GetValue("Monitoring:DisableNegotiateAuth", false);
var useNegotiate = !runningInProcessInIis && !negotiateDisabled;
var authBuilder = useNegotiate
    ? builder.Services.AddAuthentication(Microsoft.AspNetCore.Authentication.Negotiate.NegotiateDefaults.AuthenticationScheme)
    : builder.Services.AddAuthentication();
if (useNegotiate) authBuilder.AddNegotiate();
builder.Services.AddAuthorization();

var app = builder.Build();

// —— 请求关联日志（correlation-id）：每个请求带 trace id，便于跨日志排障 ——
app.Use(async (context, next) =>
{
    var correlationId = context.Request.Headers["X-Correlation-Id"].ToString();
    if (string.IsNullOrEmpty(correlationId)) correlationId = context.TraceIdentifier;
    context.Response.Headers["X-Correlation-Id"] = correlationId;
    using (app.Logger.BeginScope(new Dictionary<string, object> { ["CorrelationId"] = correlationId }))
        await next();
});

// —— 启动初始化：建库 + 基线 + 演示数据（DB 暂不可达时退避重试，避免随 SQL 重启硬崩）——
await InitializeDatabaseAsync(app);

// —— HTTPS / HSTS（生产传输安全，配置开关）——
if (app.Configuration.GetValue("Monitoring:Https:Enabled", false))
{
    app.UseHsts();
    app.UseHttpsRedirection();
}

app.UseSwagger();
app.UseSwaggerUI();
app.UseRequestDecompression();
app.UseCors();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();
// 生产单端口部署：wwwroot 由 Deploy-Service.ps1 从 web/dist 拷贝，前端与 API 同源。
app.UseDefaultFiles();
app.UseStaticFiles();
app.MapControllers();
app.MapHealthChecks("/health");
// 未匹配的 /api/* 必须 404：不能回退成 SPA 的 index.html ——
// 否则调用方/巡检脚本会拿到 HTTP 200 的 HTML，把“接口不存在”误判成“调用成功”（现场实测踩过）。
app.MapFallback("/api/{**rest}", (string? rest) => Results.NotFound(new { message = "接口不存在", path = "/api/" + rest }));
app.MapFallbackToFile("index.html");

app.Run();

static async Task InitializeDatabaseAsync(WebApplication app)
{
    const int maxAttempts = 10;
    for (var attempt = 1; ; attempt++)
    {
        try
        {
            using var scope = app.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MonitoringDbContext>();
            await DbSeeder.EnsureCreatedAsync(db);

            // 迁移版本管理（opt-in）：SQL Server 上按编号脚本有序应用并记录历史。
            // 既有库首次启用时用 Baseline 标记已具备的脚本，避免重复执行 01_init 等非幂等脚本。
            if (app.Configuration.GetValue("Monitoring:AutoMigrate", false))
            {
                var applied = await SchemaMigrator.MigrateAsync(db, app.Configuration["Monitoring:MigrationBaseline"]);
                if (applied.Count > 0) app.Logger.LogInformation("已应用数据库迁移脚本：{Scripts}", string.Join(", ", applied));
            }

            await DbSeeder.SeedBaselineAsync(db);
            var seedDemo = app.Configuration.GetValue("Monitoring:SeedDemo", false);
            if (seedDemo)
            {
                if (!app.Environment.IsDevelopment())
                    app.Logger.LogWarning("SeedDemo 已在非 Development 环境启用——生产部署必须保持 Monitoring:SeedDemo=false，避免演示 server_node 污染监控库");
                await DbSeeder.SeedDemoAsync(db, DateTime.UtcNow);
                if (scope.ServiceProvider.GetRequiredService<ISharePointGateway>() is LocalFileSharePointGateway gw)
                    await DemoArchiveInitializer.InitAsync(db, gw, DateTime.UtcNow);
            }
            return;
        }
        catch (Exception ex) when (attempt < maxAttempts)
        {
            app.Logger.LogWarning(ex, "数据库初始化失败（第 {Attempt}/{Max} 次），{Delay}s 后重试", attempt, maxAttempts, attempt * 3);
            await Task.Delay(TimeSpan.FromSeconds(attempt * 3));
        }
    }
}

// 供集成测试（WebApplicationFactory）使用
public partial class Program { }
