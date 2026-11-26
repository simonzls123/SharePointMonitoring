using System.Reflection;
using System.Text;
using Microsoft.EntityFrameworkCore;

namespace Monitoring.Infrastructure;

/// <summary>
/// 数据库迁移版本管理（贴合本项目「手写编号 SQL 脚本」的工作流，替代散落的手工执行）。
///
/// 用嵌入的 sql/NN_*.sql 脚本 + schema_migration_history 表实现：有序、幂等、可追溯、可基线。
/// - 仅对 SQL Server 生效（SQLite 测试/演示走 EnsureCreated）。
/// - 按文件名顺序应用尚未记录的脚本，每个脚本按 GO 分批执行，成功后写入历史表。
/// - 既有库采用迁移时设置 baselineThrough（如 "06"），把该编号及之前的脚本标记为「已应用」而不执行，
///   避免对已建表的库重复执行 01_init 等非幂等脚本。
/// - 默认 opt-in（Monitoring:AutoMigrate=true 才在启动时自动执行），生产可继续手工执行脚本。
/// </summary>
public static class SchemaMigrator
{
    /// <summary>在 SQL Server 上应用尚未记录的嵌入脚本。返回新应用的脚本名列表。</summary>
    public static async Task<IReadOnlyList<string>> MigrateAsync(MonitoringDbContext db, string? baselineThrough = null, CancellationToken ct = default)
    {
        if (!db.Database.IsSqlServer()) return Array.Empty<string>();

        // 现场事故（2026-09-23）：sql\43 里写了 `USE [SharePointMonitoring];`，迁移器在**测试库**上
        // 执行它之后，同一个连接的当前数据库被切到生产库 —— 后续脚本、以及本迁移器的
        // `INSERT INTO schema_migration_history`（不带库名）全部落到**别的库**上：
        // 测试库永远缺记录、真库报主键冲突，集成测试整批失败（"玩具"级：脚本能跑但结果落错库）。
        // 对策：每个批次执行前、写历史前都显式回到目标库；同时把"切换库"的脚本记一条警告。
        var targetDb = TargetDatabaseName(db);
        await EnsureHistoryTableAsync(db, ct);
        var applied = await LoadAppliedAsync(db, ct);
        var scripts = LoadEmbeddedScripts(); // 已按文件名排序
        var newlyApplied = new List<string>();

        foreach (var (name, sql) in scripts)
        {
            if (applied.Contains(name)) continue;

            // 基线：编号 <= baseline 的脚本视为既有库已具备，仅记录不执行
            if (baselineThrough != null && string.CompareOrdinal(LeadingNumber(name), baselineThrough) <= 0)
            {
                await RecordAsync(db, name, baselined: true, ct);
                continue;
            }

            foreach (var batch in SplitOnGo(sql))
            {
                if (string.IsNullOrWhiteSpace(batch)) continue;
                if (System.Text.RegularExpressions.Regex.IsMatch(batch, @"(?im)^\s*USE\s+\["))
                    Console.Error.WriteLine($"[SchemaMigrator] 警告：迁移脚本 {name} 里出现了 USE [数据库] 语句，" +
                                            $"已在本批次后强制切回 {targetDb}（脚本不应自行切换数据库，请改用显式库名前缀）");
                await UseTargetDatabaseAsync(db, targetDb, ct);
                await db.Database.ExecuteSqlRawAsync(batch, ct);
            }
            await RecordAsync(db, name, baselined: false, ct);
            newlyApplied.Add(name);
        }
        return newlyApplied;
    }

    /// <summary>目标库名（连接串里的 InitialCatalog）。</summary>
    private static string TargetDatabaseName(MonitoringDbContext db)
    {
        var cs = db.Database.GetDbConnection().ConnectionString;
        try
        {
            var builder = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(cs);
            return string.IsNullOrWhiteSpace(builder.InitialCatalog) ? "master" : builder.InitialCatalog;
        }
        catch
        {
            return "master";
        }
    }

    /// <summary>把当前连接的数据库上下文切回目标库（脚本里的 USE 会污染后续语句的作用库）。</summary>
    private static async Task UseTargetDatabaseAsync(MonitoringDbContext db, string targetDb, CancellationToken ct)
    {
        var safe = targetDb.Replace("]", "]]");
        await db.Database.ExecuteSqlRawAsync($"USE [{safe}];", ct);
    }

    private static async Task EnsureHistoryTableAsync(MonitoringDbContext db, CancellationToken ct)
    {
        await db.Database.ExecuteSqlRawAsync(@"
IF OBJECT_ID('schema_migration_history','U') IS NULL
CREATE TABLE [schema_migration_history] (
    [script_name] nvarchar(200) NOT NULL PRIMARY KEY,
    [applied_at] datetime2 NOT NULL,
    [baselined] bit NOT NULL
);", ct);
    }

    private static async Task<HashSet<string>> LoadAppliedAsync(MonitoringDbContext db, CancellationToken ct)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var conn = db.Database.GetDbConnection();
        if (conn.State != System.Data.ConnectionState.Open) await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT script_name FROM schema_migration_history";
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) names.Add(reader.GetString(0));
        return names;
    }

    private static async Task RecordAsync(MonitoringDbContext db, string name, bool baselined, CancellationToken ct)
    {
        await UseTargetDatabaseAsync(db, TargetDatabaseName(db), ct);
        await db.Database.ExecuteSqlRawAsync(
            "INSERT INTO schema_migration_history (script_name, applied_at, baselined) " +
            "SELECT {0}, SYSUTCDATETIME(), {1} WHERE NOT EXISTS " +
            "(SELECT 1 FROM schema_migration_history WITH (UPDLOCK, HOLDLOCK) WHERE script_name = {0})",
            new object[] { name, baselined }, ct);
    }

    private static List<(string name, string sql)> LoadEmbeddedScripts()
    {
        var asm = typeof(SchemaMigrator).Assembly;
        var prefix = asm.GetName().Name + ".Sql.";
        var result = new List<(string, string)>();
        foreach (var res in asm.GetManifestResourceNames().Where(n => n.StartsWith(prefix) && n.EndsWith(".sql")))
        {
            using var s = asm.GetManifestResourceStream(res)!;
            using var r = new StreamReader(s, Encoding.UTF8);
            result.Add((res.Substring(prefix.Length), r.ReadToEnd()));
        }
        return result.OrderBy(x => x.Item1, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>按独占一行的 GO 分批（T-SQL 批分隔符，EF ExecuteSqlRaw 不识别 GO）。</summary>
    private static IEnumerable<string> SplitOnGo(string sql)
    {
        var sb = new StringBuilder();
        foreach (var line in sql.Split('\n'))
        {
            if (line.Trim().Equals("GO", StringComparison.OrdinalIgnoreCase))
            {
                yield return sb.ToString();
                sb.Clear();
            }
            else sb.Append(line).Append('\n');
        }
        if (sb.Length > 0) yield return sb.ToString();
    }

    /// <summary>取脚本名前导编号（"06_xxx.sql" → "06"）。</summary>
    private static string LeadingNumber(string name)
    {
        var i = name.IndexOf('_');
        return i > 0 ? name.Substring(0, i) : name;
    }
}
