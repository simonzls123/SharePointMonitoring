// Monitoring.SqlCollector 入口：远程只读查询 SQL DMV，并通过独立 TVP 存储过程直写 Monitoring DB。
using Microsoft.Extensions.Hosting;
using Monitoring.SqlCollector;
using Monitoring.SqlCollector.Config;

namespace Monitoring.SqlCollector
{
    /// <summary>显式入口类（非顶层语句）：避免全局 Program 与 Monitoring.Api 冲突（测试程序集同时引用两者时 CS0433）。</summary>
    public static class Program
    {
        public static void Main(string[] args)
        {
            var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
            {
                Args = args,
                // 防御性加固：Windows 服务 CWD 可能是 System32，显式锚定安装目录加载 appsettings（.NET 7+ 本身会回退，双保险）。
                ContentRootPath = AppContext.BaseDirectory
            });
            builder.Services.AddWindowsService(options =>
            {
                options.ServiceName = "SharePointMonitoring.SqlCollector";
            });

            var options = new SqlCollectorOptions();
            builder.Configuration.GetSection("SqlCollector").Bind(options);
            builder.Services.AddSingleton(options);
            // 必须先于 SqlCollectorService 注册：确保采集开始前 Job Object 硬限制已生效（总 PRD v2 AC-13）。
            builder.Services.AddHostedService<Runtime.SqlCollectorResourceLimitService>();
            builder.Services.AddHostedService<SqlCollectorService>();

            var host = builder.Build();
            host.Run();
        }
    }
}
