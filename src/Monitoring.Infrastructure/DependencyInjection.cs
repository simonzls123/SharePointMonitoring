using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Monitoring.Infrastructure;

public enum DbProvider
{
    Sqlite,
    SqlServer
}

/// <summary>Infrastructure 服务注册扩展。</summary>
public static class DependencyInjection
{
    public static IServiceCollection AddMonitoringInfrastructure(
        this IServiceCollection services, string connectionString, DbProvider provider = DbProvider.SqlServer,
        int commandTimeoutSeconds = 120)
    {
        services.AddDbContext<MonitoringDbContext>(options =>
        {
            switch (provider)
            {
                case DbProvider.SqlServer:
                    // 生产 SQL Server：开启瞬态故障重试，扛住 SQL 重启/AG 故障转移的短暂不可用。
                    // CommandTimeout 必须显式抬高：EF 默认 30s，在与 SharePoint 内容库共享的繁忙实例上
                    // 做大批量采集 INSERT（ULS/事件日志数万行 + nvarchar(max)）常超 30s → 整批超时 500 →
                    // Agent 写 spool 永久重试形成毒批。真实环境(2026-06-14)实测：中心日志大量
                    // "Execution Timeout Expired"。抬到 120s（与 Agent 上传超时一致）后大批量入库不再超时。
                    options.UseSqlServer(connectionString, sql =>
                    {
                        sql.EnableRetryOnFailure(
                            maxRetryCount: 5, maxRetryDelay: TimeSpan.FromSeconds(10), errorNumbersToAdd: null);
                        sql.CommandTimeout(commandTimeoutSeconds);
                    });
                    break;
                default:
                    options.UseSqlite(connectionString);
                    break;
            }
            options.UseSnakeCaseNamingConvention();
        });

        return services;
    }

    // 中心永远只连 SQL Server：仅当显式 value=="sqlite"（如集成测试）才用 SQLite；
    // 其余（含缺省 null / 未知值）一律 SqlServer，杜绝"读不到配置 → 静默退回 SQLite"。
    public static DbProvider ParseProvider(string? value) =>
        string.Equals(value, "sqlite", StringComparison.OrdinalIgnoreCase) ? DbProvider.Sqlite : DbProvider.SqlServer;

    /// <summary>
    /// 解析中心数据库连接（强约束，防止误连 SQLite）：
    ///  ① 必须有连接串，否则抛错（不再回退 "Data Source=monitoring.db"）；
    ///  ② 非开发环境禁止 SQLite —— 中心永远只连 SQL Server。
    /// 返回 (连接串, Provider)。集成测试在 Development 下显式 Provider=sqlite 仍可用。
    /// </summary>
    public static (string ConnectionString, DbProvider Provider) ResolveDb(IConfiguration cfg, bool isDevelopment)
    {
        var raw = cfg["Monitoring:ConnectionString"];
        if (string.IsNullOrWhiteSpace(raw))
            throw new InvalidOperationException(
                "未配置 Monitoring:ConnectionString —— 中心必须显式提供 SQL Server 连接串（已禁用 SQLite 默认回退）。" +
                "请确认 appsettings.json 被正确加载：从 exe 所在目录启动，或用 --contentRoot 指向 bin 目录。");
        var conn = ExpandEnvironment(raw);
        // 未展开的 ${...} 占位 = 环境变量缺失：直接失败并列出缺失变量名，避免带着字面占位去连库（R0 安全清理）。
        var missing = System.Text.RegularExpressions.Regex.Matches(conn, @"\$\{([A-Za-z_][A-Za-z0-9_]*)\}")
            .Select(m => m.Groups[1].Value).Distinct().ToList();
        if (missing.Count > 0)
            throw new InvalidOperationException(
                $"连接串引用了未设置的环境变量：{string.Join(", ", missing.Select(v => "$" + "{" + v + "}"))} —— 请先在机器/服务环境注入后再启动。");
        var provider = ParseProvider(cfg["Monitoring:Provider"]);
        if (provider == DbProvider.Sqlite && !isDevelopment)
            throw new InvalidOperationException(
                "非开发环境禁止使用 SQLite —— 中心永远只连 SQL Server。请设 Monitoring:Provider=sqlserver（或移除该项）。");
        return (conn, provider);
    }

    /// <summary>
    /// 展开字符串中的 ${ENV_VAR} 占位为环境变量值（机密治理：连接串口令不落明文配置文件）。
    /// 例：连接串写 "...Password=${SP_DB_PASSWORD}..."，运行时从环境变量注入。未设置则保留占位（便于发现配置缺失）。
    /// </summary>
    public static string ExpandEnvironment(string? value)
    {
        if (string.IsNullOrEmpty(value)) return value ?? string.Empty;
        return System.Text.RegularExpressions.Regex.Replace(value!, @"\$\{([A-Za-z_][A-Za-z0-9_]*)\}",
            m => Environment.GetEnvironmentVariable(m.Groups[1].Value) ?? m.Value);
    }
}
