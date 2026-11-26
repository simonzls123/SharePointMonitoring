using System;
using System.IO;
using System.ServiceProcess;
using System.Threading;
using System.Threading.Tasks;

namespace Archive.Agent
{
    /// <summary>
    /// Archive Agent Windows Service 宿主（设计文档 5.2 / 29.2）。
    /// 目标框架 .NET Framework 4.7.2，可运行在 4.7.2 / 4.8。
    /// 部署：sc.exe create ArchiveAgent binPath= "<path>\Archive.Agent.exe" start= auto
    /// 卸载：sc.exe delete ArchiveAgent
    /// </summary>
    public sealed class ArchiveAgentService : ServiceBase
    {
        public const string Name = "SharePointArchiveAgent";

        private CancellationTokenSource? _cts;
        private Task? _runTask;
        private CenterClient? _center;

        public ArchiveAgentService()
        {
            ServiceName = Name;
            CanStop = true;
            CanShutdown = true;
        }

        protected override void OnStart(string[] args)
        {
            var options = LoadOptions();
            EnsureDirectories(options);
            _cts = new CancellationTokenSource();
            _center = new CenterClient(options, msg => Log(options, msg));
            var worker = new AgentWorker(options, _center, msg => Log(options, msg));
            _runTask = Task.Run(() => worker.RunAsync(_cts.Token));
        }

        protected override void OnStop()
        {
            try
            {
                _cts?.Cancel();
                _runTask?.Wait(TimeSpan.FromSeconds(15));
            }
            catch { }
            finally
            {
                _center?.Dispose();
                _cts?.Dispose();
            }
        }

        protected override void OnShutdown() => OnStop();

        /// <summary>独立程序入口：支持作为 Windows Service 或控制台运行。</summary>
        public static int RunStandalone(string[] args)
        {
            // 支持 --config <path>（与 Access.Collector 一致）：多实例部署时便于指定不同配置文件，
            // 缺省仍为 exe 同目录的 archiveagent.config.json（实测：忽略该参数会静默用默认配置，指向错误中心）。
            var isConsole = args != null && Array.Exists(args, a =>
                a.Equals("console", StringComparison.OrdinalIgnoreCase) ||
                a.Equals("--console", StringComparison.OrdinalIgnoreCase));
            ConfigPathOverride = ResolveConfigOverride(args);
            if (isConsole)
            {
                return RunInConsole();
            }

            // 默认：作为 Windows Service 运行（在非服务上下文中调用时会失败，提示用法）
            try
            {
                ServiceBase.Run(new ServiceBase[] { new ArchiveAgentService() });
                return 0;
            }
            catch (Exception ex)
            {
                Console.WriteLine("Archive.Agent 必须作为 Windows Service 运行，或加 console 参数以控制台模式运行。");
                Console.WriteLine("错误：" + ex.Message);
                return 1;
            }
        }

        /// <summary>命令行 --config 指定的配置文件（null = 默认 exe 同目录）。</summary>
        internal static string? ConfigPathOverride { get; private set; }

        private static string? ResolveConfigOverride(string[]? args)
        {
            if (args == null) return null;
            for (var i = 0; i < args.Length - 1; i++)
                if (args[i].Equals("--config", StringComparison.OrdinalIgnoreCase)) return args[i + 1];
            return null;
        }

        private static int RunInConsole()
        {
            var options = LoadOptions();
            EnsureDirectories(options);
            using (var cts = new CancellationTokenSource())
            using (var client = new CenterClient(options, msg => { Log(options, msg); Console.WriteLine(msg); }))
            {
                Console.CancelKeyPress += (s, e) => { e.Cancel = true; cts.Cancel(); };
                var worker = new AgentWorker(options, client, msg => { Log(options, msg); Console.WriteLine(msg); });
                try { worker.RunAsync(cts.Token).GetAwaiter().GetResult(); }
                catch (OperationCanceledException) { }
            }
            return 0;
        }

        internal static ArchiveAgentOptions LoadOptions()
        {
            var configPath = string.IsNullOrWhiteSpace(ConfigPathOverride)
                ? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "archiveagent.config.json")
                : ConfigPathOverride!;
            // 先确保日志目录存在，配置解析失败的告警才有处可写
            try { Directory.CreateDirectory(LogDir()); } catch { }
            return ArchiveAgentOptions.Load(configPath, msg => Log(null, msg));
        }

        internal static void EnsureDirectories(ArchiveAgentOptions options)
        {
            // 存储根目录不再由 Agent 预建——它由中心配置页下发（通常是 NAS/UNC），每个任务现取现用（单一真相源）。
            try { Directory.CreateDirectory(options.SharePointRoot); }
            catch (Exception ex) { Log(options, $"创建 SharePoint 模拟目录失败 {options.SharePointRoot}：{ex.Message}"); }
            try { Directory.CreateDirectory(LogDir()); } catch { }
        }

        internal static string LogDir() => Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "logs");

        internal static void Log(ArchiveAgentOptions? options, string message)
        {
            try
            {
                var file = Path.Combine(LogDir(), "archive-agent.log");
                File.AppendAllText(file, DateTime.UtcNow.ToString("O") + " " + message + Environment.NewLine);
            }
            catch { }
        }
    }
}
