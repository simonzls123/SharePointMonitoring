// Monitoring.Agent 入口（部署在 WFE / App/Search 服务器）。
// 采集 IIS 日志增量并上传中心，定期心跳。PerfCounter/Event Log/ULS 采集在生产 Windows 环境扩展。
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Monitoring.Agent;
using Monitoring.Agent.Config;
using Monitoring.Agent.Runtime;

namespace Monitoring.Agent.Host
{
    internal static class AgentProgram
    {
        public static void Main(string[] args)
        {
            var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder(
                new HostApplicationBuilderSettings
                {
                    Args = args,
                    // 防御性加固：Windows 服务 CWD 可能是 System32，显式锚定安装目录加载 appsettings（.NET 7+ 本身会回退，双保险）。
                    ContentRootPath = AppContext.BaseDirectory
                });
            builder.Services.AddWindowsService(options =>
            {
                options.ServiceName = "SharePointMonitoring.Agent";
            });
            // 服务模式下 Console 不可见：写 Windows 事件日志（Application），便于远程诊断采集问题。
            builder.Logging.AddEventLog(settings =>
            {
                settings.LogName = "Application";
                settings.SourceName = "SharePointMonitoring.Agent";
            });

            var options = new AgentOptions();
            builder.Configuration.GetSection("Agent").Bind(options);
            options.ResourceLimits.Validate();
            builder.Services.AddSingleton(options);
            // 必须先于 AgentService 注册：HostedService 按注册顺序启动，确保采集开始前硬限制已生效。
            builder.Services.AddSingleton<AgentResourceLimitService>();
            builder.Services.AddSingleton<IAgentResourceGovernor>(sp =>
                sp.GetRequiredService<AgentResourceLimitService>());
            builder.Services.AddSingleton<IHostedService>(sp =>
                sp.GetRequiredService<AgentResourceLimitService>());
            builder.Services.AddHostedService<AgentService>();

            var host = builder.Build();
            host.Run();
        }
    }
}
