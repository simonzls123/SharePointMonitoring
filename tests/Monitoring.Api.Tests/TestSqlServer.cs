using Microsoft.Data.SqlClient;

namespace Monitoring.Api.Tests;

/// <summary>
/// 真实 SQL Server 测试基础设施（用户决定：不用 SQLite）。
/// 凭据解析顺序：环境变量 SP_TEST_SQL_CS（完整连接串，最高优先）→
/// 环境变量 SP_DB_SERVER/SP_DB_USER/SP_DB_PASSWORD → 本地 tests/.test-secrets.json（gitignore，不入仓库）。
/// 每个测试工厂创建独立数据库 SPM_Test_&lt;guid&gt;，用完 DROP。
/// </summary>
public static class TestSqlServer
{
    public static string MasterConnectionString { get; }

    static TestSqlServer()
    {
        var explicitCs = Environment.GetEnvironmentVariable("SP_TEST_SQL_CS");
        if (!string.IsNullOrWhiteSpace(explicitCs))
        {
            MasterConnectionString = new SqlConnectionStringBuilder(explicitCs) { InitialCatalog = "master" }.ConnectionString;
            return;
        }

        var server = Environment.GetEnvironmentVariable("SP_DB_SERVER");
        var user = Environment.GetEnvironmentVariable("SP_DB_USER");
        var password = Environment.GetEnvironmentVariable("SP_DB_PASSWORD");

        if (string.IsNullOrWhiteSpace(server) || string.IsNullOrWhiteSpace(user) || string.IsNullOrWhiteSpace(password))
        {
            var secretsFile = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".test-secrets.json");
            if (!File.Exists(secretsFile))
                secretsFile = Path.Combine(FindRepoRoot(), "tests", ".test-secrets.json");
            if (File.Exists(secretsFile))
            {
                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(secretsFile));
                var root = doc.RootElement;
                server ??= root.TryGetProperty("server", out var s) ? s.GetString() : null;
                user ??= root.TryGetProperty("user", out var u) ? u.GetString() : null;
                password ??= root.TryGetProperty("password", out var p) ? p.GetString() : null;
            }
        }

        if (string.IsNullOrWhiteSpace(server) || string.IsNullOrWhiteSpace(user) || string.IsNullOrWhiteSpace(password))
            throw new InvalidOperationException(
                "缺少测试 SQL Server 凭据：请设置环境变量 SP_TEST_SQL_CS（完整连接串）或 SP_DB_SERVER/SP_DB_USER/SP_DB_PASSWORD，或创建 tests/.test-secrets.json");

        MasterConnectionString = new SqlConnectionStringBuilder
        {
            DataSource = server,
            InitialCatalog = "master",
            UserID = user,
            Password = password,
            Encrypt = true,
            TrustServerCertificate = true
        }.ConnectionString;
    }

    private static string? FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "SharePointMonitoring.sln"))) return dir.FullName;
            dir = dir.Parent;
        }
        return null;
    }

    /// <summary>创建独立测试数据库，返回其连接串（不带 InitialCatalog 由调用方拼接）。</summary>
    public static string CreateDatabase(string dbName)
    {
        using var conn = new SqlConnection(MasterConnectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"IF DB_ID(N'{dbName}') IS NULL CREATE DATABASE [{dbName}]";
        cmd.ExecuteNonQuery();
        return ConnectionString(dbName);
    }

    /// <summary>测试库连接串（Encrypt=True + 信任自签证书，仅测试环境）。</summary>
    public static string ConnectionString(string dbName)
    {
        var builder = new SqlConnectionStringBuilder(MasterConnectionString) { InitialCatalog = dbName };
        return builder.ConnectionString;
    }

    /// <summary>删除测试数据库（尽力而为）。</summary>
    public static void DropDatabase(string dbName)
    {
        try
        {
            using var conn = new SqlConnection(MasterConnectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"""
                IF DB_ID(N'{dbName}') IS NOT NULL
                BEGIN
                    ALTER DATABASE [{dbName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                    DROP DATABASE [{dbName}];
                END
                """;
            cmd.ExecuteNonQuery();
        }
        catch { /* 清理失败不掩盖测试结果 */ }
    }
}
