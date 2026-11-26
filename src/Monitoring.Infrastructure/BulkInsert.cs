using System.Data;
using System.Reflection;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Monitoring.Infrastructure;

/// <summary>
/// 海量采集表（uls/event/iis raw）的高吞吐批量插入。
/// 真实环境(2026-06-14)性能实测：EF Core 走 MERGE 批量(~42 行/语句)在与 SharePoint 内容库共享的繁忙实例上
/// 每条 MERGE ~600ms（提交/WRITELOG 争用），500 行需 ~7s、2000 行需 ~30s（~70 行/秒），会拖垮共享实例。
/// SqlBulkCopy 单流、少往返、日志记录更省，实测把同样插入降到亚秒级；对内容库争用也更小。
/// SqlServer 走 SqlBulkCopy；SQLite（测试）回退 AddRange+SaveChanges。列映射取自 EF 模型（snake_case 一致），
/// 跳过自增 IDENTITY 主键由库生成。
/// </summary>
public static class BulkInsert
{
    public static async Task BulkInsertAsync<T>(MonitoringDbContext db, IReadOnlyList<T> rows, CancellationToken ct = default) where T : class
    {
        if (rows.Count == 0) return;

        var conn = db.Database.GetDbConnection();
        if (conn is not SqlConnection sqlConn)
        {
            // SQLite / 其它 Provider：回退 EF（测试路径，量小）
            db.Set<T>().AddRange(rows);
            await db.SaveChangesAsync(ct);
            return;
        }

        var et = db.Model.FindEntityType(typeof(T))
            ?? throw new InvalidOperationException($"实体 {typeof(T).Name} 不在模型中");
        var table = et.GetTableName()!;
        var sid = StoreObjectIdentifier.Table(table, et.GetSchema());

        // 取列：跳过自增主键（IDENTITY 由库生成）、影子属性（无 PropertyInfo）
        var cols = new List<(string col, PropertyInfo pi)>();
        foreach (var p in et.GetProperties())
        {
            if (p.IsPrimaryKey() && p.ValueGenerated == ValueGenerated.OnAdd) continue;
            if (p.PropertyInfo == null) continue;
            var col = p.GetColumnName(sid);
            if (col == null) continue;
            cols.Add((col, p.PropertyInfo));
        }

        var dt = new DataTable();
        foreach (var (col, pi) in cols)
            dt.Columns.Add(col, Nullable.GetUnderlyingType(pi.PropertyType) ?? pi.PropertyType);
        foreach (var row in rows)
        {
            var values = new object?[cols.Count];
            for (int i = 0; i < cols.Count; i++)
                values[i] = cols[i].pi.GetValue(row) ?? DBNull.Value;
            dt.Rows.Add(values);
        }

        if (conn.State != ConnectionState.Open) await conn.OpenAsync(ct);
        // 不加 TABLOCK：避免对表取批量更新锁；默认行锁 + 分批 2000，吞吐已远超 EF MERGE，且不与内容库争表锁
        using var bulk = new SqlBulkCopy(sqlConn)
        {
            DestinationTableName = table,
            BulkCopyTimeout = 120,
            BatchSize = 2000
        };
        foreach (var (col, _) in cols) bulk.ColumnMappings.Add(col, col);
        await bulk.WriteToServerAsync(dt, ct);
    }
}
