using System;
using System.Linq;
using System.ServiceProcess;
using System.Threading.Tasks;

namespace Access.Collector
{
    internal static class Program
    {
        private static void Main(string[] args)
        {
            var configPath = AppDomain.CurrentDomain.BaseDirectory + "accesscollector.config.json";
            for (var i = 0; i < args.Length - 1; i++)
                if (string.Equals(args[i], "--config", StringComparison.OrdinalIgnoreCase)) configPath = args[i + 1];
            var options = CollectorOptions.Load(configPath, m => Console.WriteLine(m));

            if (args.Any(a => string.Equals(a, "--console", StringComparison.OrdinalIgnoreCase)))
            {
                // 只跑一次 OM 平台健康采集（Health Analyzer / Timer Job / Search / Cache / WFE）
                if (args.Any(a => string.Equals(a, "--platform-health", StringComparison.OrdinalIgnoreCase)))
                {
                    using (var center = new CenterAccessClient(options, AccessCollectorService.Log))
                    {
                        var payload = PlatformHealthCollector.Collect(options, AccessCollectorService.Log);
                        var ok = center.PushPlatformHealthAsync(payload, System.Threading.CancellationToken.None)
                            .GetAwaiter().GetResult();
                        Console.WriteLine(ok
                            ? $"平台健康采集完成：HA critical={payload.HealthAnalyzerCriticalCount}，Timer failures={payload.TimerJobFailureCount}，Search={payload.SearchServiceStatus}"
                            : "平台健康上报失败（见日志）");
                    }
                    return;
                }
                // 只跑一次农场盘点（容量风险数据生产者；不采 IIS 日志）
                if (args.Any(a => string.Equals(a, "--inventory", StringComparison.OrdinalIgnoreCase)))
                {
                    using (var center = new CenterAccessClient(options, AccessCollectorService.Log))
                    {
                        var payload = FarmInventoryCollector.Collect(options, AccessCollectorService.Log,
                            options.InventoryWebApplicationUrls, options.InventorySiteUrls);
                        var ok = center.PushInventoryAsync(payload, System.Threading.CancellationToken.None)
                            .GetAwaiter().GetResult();
                        Console.WriteLine(ok
                            ? $"农场盘点完成：Web 应用 {payload.WebApplications.Count} 个，网站集 {payload.SiteCollections.Count} 个"
                            : "农场盘点上报失败（见日志）");
                    }
                    return;
                }
                if (args.Any(a => string.Equals(a, "--once", StringComparison.OrdinalIgnoreCase)))
                {
                    var svcOnce = new AccessCollectorService(options);
                    using (var center = new CenterAccessClient(options, AccessCollectorService.Log))
                    {
                        center.PushHeartbeatAsync(System.Threading.CancellationToken.None).GetAwaiter().GetResult();
                        svcOnce.RunCycleAsync(center, System.Threading.CancellationToken.None).GetAwaiter().GetResult();
                    }
                    Console.WriteLine("Access.Collector 单轮采集完成");
                    return;
                }
                Console.WriteLine("Access.Collector 以控制台模式运行（Ctrl+C 退出）");
                var svc = new AccessCollectorService(options);
                var task = svc.RunAsync(new System.Threading.CancellationTokenSource().Token);
                task.Wait();
                return;
            }

            ServiceBase.Run(new AccessCollectorService(options));
        }
    }
}
