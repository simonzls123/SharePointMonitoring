using Microsoft.Data.SqlClient;

namespace Monitoring.SqlCollector.Sql;

/// <summary>
/// SQL 查询执行抽象。隔离真实 DMV 访问，使采集算法可在无 SQL 环境下测试。
/// </summary>
public interface ISqlQueryExecutor
{
    Task<List<IReadOnlyDictionary<string, object?>>> QueryAsync(string sql, int timeoutSeconds, CancellationToken ct = default);
}

/// <summary>基于 Microsoft.Data.SqlClient 的只读 DMV 执行器（设计文档 5 / 7.3.2）。</summary>
public sealed class SqlClientExecutor : ISqlQueryExecutor
{
    private readonly string _connectionString;
    public SqlClientExecutor(string connectionString) => _connectionString = connectionString;

    public async Task<List<IReadOnlyDictionary<string, object?>>> QueryAsync(string sql, int timeoutSeconds, CancellationToken ct = default)
    {
        var rows = new List<IReadOnlyDictionary<string, object?>>();
        await using var conn = new SqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = timeoutSeconds };
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < reader.FieldCount; i++)
                row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            rows.Add(row);
        }
        return rows;
    }
}
