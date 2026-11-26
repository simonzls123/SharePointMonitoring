using System;

namespace Archive.Agent
{
    /// <summary>
    /// Archive Agent 入口（.NET Framework 4.7.2 Windows Service）。
    /// 支持作为 Windows Service 运行（默认），或用 "console" 参数在前台调试运行。
    /// 配置文件：archiveagent.config.json（与 exe 同目录），可配置中心地址、Token、存储路径、限速等。
    /// </summary>
    internal static class Program
    {
        private static int Main(string[] args)
        {
            return ArchiveAgentService.RunStandalone(args);
        }
    }
}
