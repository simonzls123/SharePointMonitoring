// Monitoring.Worker 入口。
// 后台任务：5 分钟请求聚合、预警评估、Site 风险评分、Content DB 增长预测、归档候选扫描。
using Archive.Core.Abstractions;
using Archive.Core.SharePoint;
using Archive.Core.Storage;
using Monitoring.Domain.Notifications;
using Monitoring.Infrastructure;
using Monitoring.Worker;

var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { Args = args, ContentRootPath = AppContext.BaseDirectory });
builder.Services.AddWindowsService(options =>
{
    options.ServiceName = "SharePointMonitoring.Worker";
});

var (conn, provider) = DependencyInjection.ResolveDb(builder.Configuration, builder.Environment.IsDevelopment());
builder.Services.AddMonitoringInfrastructure(conn, provider);

var spRoot = builder.Configuration["Archive:SharePointRoot"] ?? Path.Combine(AppContext.BaseDirectory, "archive-demo", "sp");
builder.Services.AddSingleton<ISharePointGateway>(_ => new LocalFileSharePointGateway(spRoot));

// 归档存储（供到期处置删除使用）。Worker 侧本地后端 + 可选加密；云后端由中心 API 承担。
var storeRoot = builder.Configuration["Archive:StorageRoot"] ?? Path.Combine(AppContext.BaseDirectory, "archive-demo", "store");
builder.Services.AddSingleton<IArchiveStorage>(_ =>
{
    IArchiveStorage s = new LocalArchiveStorage(storeRoot);
    var key = builder.Configuration["Archive:EncryptionKey"];
    return string.IsNullOrWhiteSpace(key) ? s : new EncryptingArchiveStorage(s, EncryptingArchiveStorage.DeriveKey(key));
});

// 预警邮件通知（设计文档 11 / 17.2），SMTP 配置取 Monitoring:Notification 节
var notifOpts = new NotificationOptions();
builder.Configuration.GetSection("Monitoring:Notification").Bind(notifOpts);
builder.Services.AddSingleton(notifOpts);
builder.Services.AddSingleton<IEmailSender, SmtpEmailSender>();
builder.Services.AddSingleton<NotificationService>();

builder.Services.AddHostedService<SchedulerService>();

var host = builder.Build();

// 确保数据库与基线规则存在（与中心 API 共用同一 Monitoring DB）
using (var scope = host.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<MonitoringDbContext>();
    await DbSeeder.EnsureCreatedAsync(db);
    await DbSeeder.SeedBaselineAsync(db);
}

host.Run();
