using Microsoft.EntityFrameworkCore;
using Monitoring.Infrastructure;

namespace Monitoring.Api.Tests;

/// <summary>
/// 由 EF 模型生成 SQL Server 初始化脚本交付物（设计文档第 26 节）。
/// 以 EF 模型为 schema 真相源，避免手写 DDL 与实体不一致。
/// </summary>
public class SqlScriptGenerationTests
{
    [Fact]
    public void GenerateSqlServerInitScript()
    {
        var options = new DbContextOptionsBuilder<MonitoringDbContext>()
            .UseSqlServer("Server=.;Database=SharePointMonitoring;Trusted_Connection=True;TrustServerCertificate=True;")
            .UseSnakeCaseNamingConvention()
            .Options;

        using var db = new MonitoringDbContext(options);
        var script = db.Database.GenerateCreateScript();

        var repoRoot = FindRepoRoot();
        var sqlDir = Path.Combine(repoRoot, "sql");
        Directory.CreateDirectory(sqlDir);

        var header =
            "-- ============================================================\n" +
            "-- SharePoint 2019 监测预警与分 Site 部署决策系统\n" +
            "-- SQL Server 初始化脚本（由 EF Core 模型自动生成，请勿手工修改字段）\n" +
            "-- 设计文档：第 9 节数据库设计、29.13 归档表\n" +
            "-- 用法：先 CREATE DATABASE [SharePointMonitoring]，再在该库执行本脚本\n" +
            "-- 注意：iis_request_raw / request_5min_summary / sql_connection_1min 等大表\n" +
            "--       生产环境建议按时间分区并配置清理策略（设计文档 9.4）\n" +
            "-- ============================================================\n\n";

        File.WriteAllText(Path.Combine(sqlDir, "01_init_schema_sqlserver.sql"), header + script);

        Assert.Contains("site_collection", script);
        Assert.Contains("archive_item", script);
        Assert.Contains("site_risk_score_daily", script);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "SharePointMonitoring.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("未找到解决方案根目录");
    }
}
