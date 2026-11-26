using System.Text.Json;
using DocPreview;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);

// 三种部署形态共用一份产物：IIS 托管 / Windows 服务 / 直接 dotnet DocPreview.dll 跑
builder.Host.UseWindowsService(options => options.ServiceName = "DocPreview");

builder.Services.Configure<PreviewOptions>(builder.Configuration.GetSection("Preview"));
builder.Services.Configure<ConversionOptions>(builder.Configuration.GetSection("Conversion"));
builder.Services.Configure<RepairOptions>(builder.Configuration.GetSection("Repair"));

builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
    o.SerializerOptions.DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull;
});

builder.Services.AddSingleton(sp => new WorkDirs(
    sp.GetRequiredService<IOptions<ConversionOptions>>(),
    sp.GetRequiredService<IWebHostEnvironment>()));
builder.Services.AddSingleton<SessionStore>();
builder.Services.AddSingleton<AuditLog>();
builder.Services.AddSingleton<ConversionManager>();
builder.Services.AddSingleton<ContentFetcher>();
builder.Services.AddSingleton<PreviewResolver>();
builder.Services.AddSingleton<StreamGate>();
builder.Services.AddHostedService<SessionSweeper>();
builder.Services.AddHostedService<ConversionBootstrap>();

builder.Services.AddHttpClient("upstream", c =>
    {
        // 超时由 CancellationToken 控制（要按文件大小给足时间），这里不设固定 Timeout
        c.Timeout = Timeout.InfiniteTimeSpan;
        c.DefaultRequestHeaders.UserAgent.ParseAdd("DocPreview/3.1");
    })
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        AllowAutoRedirect = false,                     // 防 SSRF：不跟随 302 到白名单外的地址
        ConnectTimeout = TimeSpan.FromSeconds(15),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        AutomaticDecompression = System.Net.DecompressionMethods.None
    });

var app = builder.Build();

app.UseStaticFiles();
DocPreviewEndpoints.Map(app);

var lifetime = app.Services.GetRequiredService<IHostApplicationLifetime>();
lifetime.ApplicationStarted.Register(() =>
{
    var log = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("DocPreview");
    var conversion = app.Services.GetRequiredService<ConversionManager>();
    var options = app.Services.GetRequiredService<IOptions<PreviewOptions>>().Value;
    log.LogInformation("DocPreview 已启动：转换={Conversion}，编辑={Edit}，白名单={Hosts}",
        conversion.Enabled ? conversion.Version : "不可用(" + conversion.DisabledReason + ")",
        options.EditEnabled, string.Join(",", options.AllowedHosts));
});

app.Run();

/// <summary>取流并发闸门（PRD §15 MaxConcurrentStreams）。</summary>
public sealed class StreamGate
{
    private readonly SemaphoreSlim _gate;
    public StreamGate(IOptions<PreviewOptions> opt) =>
        _gate = new SemaphoreSlim(Math.Max(1, opt.Value.MaxConcurrentStreams), Math.Max(1, opt.Value.MaxConcurrentStreams));
    public Task WaitAsync(CancellationToken ct) => _gate.WaitAsync(ct);
    public void Release() => _gate.Release();
}

/// <summary>供集成测试使用（WebApplicationFactory 需要能引用到 Program）。</summary>
public partial class Program;
