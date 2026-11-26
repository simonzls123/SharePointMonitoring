using System.Diagnostics;
using System.Reflection;
using System.Runtime.Serialization;
using Microsoft.Data.SqlClient;
using Monitoring.Agent.Upload;
using Monitoring.SqlCollector.Sql;

namespace Monitoring.Api.Tests;

/// <summary>R2：spool 内存索引（消除 O(n²)）+ 错误四分类（总 PRD v2 10.5）。</summary>
public sealed class R2SpoolAndClassificationTests
{
    private static string NewDir()
        => Path.Combine(Path.GetTempPath(), "spm-r2-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public void SpoolIndex_TenThousandFiles_PendingUsesMemoryIndexAndCountsStayAccurate()
    {
        var dir = NewDir();
        try
        {
            Directory.CreateDirectory(dir);
            // 直接落盘 10 万个批次文件（不经过 WriteAsync，模拟大积压恢复场景；AC-16）。
            for (var i = 0; i < 100_000; i++)
                File.WriteAllText(Path.Combine(dir, $"{DateTime.UtcNow:yyyyMMddHHmmssfff}-{i:D6}.batch.json.gz"), "{}");

            var store = new LocalSpoolStore(dir, minFreeBytes: 0, log: _ => { });
            Assert.Equal(100_000, store.Count);

            // 内存索引：连续 Pending(1) 十万次不应随积压量退化（O(log n) 取最旧）。
            var sw = Stopwatch.StartNew();
            string? first = null;
            for (var i = 0; i < 100_000; i++)
                first = store.Pending(1).FirstOrDefault();
            sw.Stop();
            Assert.NotNull(first);
            Assert.True(sw.ElapsedMilliseconds < 30_000,
                $"10 万次 Pending(1) 耗时 {sw.ElapsedMilliseconds}ms，疑似退化为全目录枚举");

            // 删除一半后索引同步。
            var all = store.Pending(100_000).ToList();
            Assert.Equal(100_000, all.Count);
            foreach (var f in all.Take(50_000))
                store.Remove(f);
            Assert.Equal(50_000, store.Count);
            Assert.Equal(50_000, store.Pending(100_000).Count());
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public async Task SpoolIndex_WriteAndMoveToQuarantine_KeepIndexInSync()
    {
        var dir = NewDir();
        try
        {
            var store = new LocalSpoolStore(dir, minFreeBytes: 0, log: _ => { });
            var written = await store.WriteAsync("""{"batchId":"b1","items":[]}""");
            Assert.Equal(1, store.Count);
            Assert.Contains(written, store.Pending(10));

            var quarantined = store.MoveToQuarantine(written, "test");
            Assert.Equal(0, store.Count);
            Assert.True(File.Exists(quarantined));
            Assert.DoesNotContain(written, store.Pending(10));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Theory]
    [InlineData(229, UploadFailureKind.BlockedConfiguration)]   // 权限不足
    [InlineData(208, UploadFailureKind.BlockedConfiguration)]   // 对象不存在
    [InlineData(2812, UploadFailureKind.BlockedConfiguration)]  // 存储过程不存在
    [InlineData(18456, UploadFailureKind.BlockedConfiguration)] // 登录失败
    [InlineData(51065, UploadFailureKind.BlockedConfiguration)] // Agent 主体绑定
    [InlineData(51070, UploadFailureKind.Permanent)]            // 明确坏批次
    [InlineData(51079, UploadFailureKind.Permanent)]
    [InlineData(-2, UploadFailureKind.Transient)]               // 超时
    [InlineData(1205, UploadFailureKind.Transient)]             // 死锁
    public void AgentClassify_MapsErrorNumbers(int number, UploadFailureKind expected)
        => Assert.Equal(expected, SqlStoredProcedureUploadClient.Classify(MakeSqlException(number)));

    [Theory]
    [InlineData(229, SqlCollectorWriteFailureKind.BlockedConfiguration)]
    [InlineData(2812, SqlCollectorWriteFailureKind.BlockedConfiguration)]
    [InlineData(51160, SqlCollectorWriteFailureKind.BlockedConfiguration)] // CollectorId 绑定
    [InlineData(51170, SqlCollectorWriteFailureKind.Permanent)]
    [InlineData(-2, SqlCollectorWriteFailureKind.Transient)]
    [InlineData(2601, SqlCollectorWriteFailureKind.Permanent)] // 唯一索引冲突：重放必然再冲突，必须隔离出队
    [InlineData(2627, SqlCollectorWriteFailureKind.Permanent)] // 唯一约束冲突
    public void SqlCollectorClassify_MapsErrorNumbers(int number, SqlCollectorWriteFailureKind expected)
        => Assert.Equal(expected, SqlCollectorStoredProcedureWriter.Classify(MakeSqlException(number)));

    /// <summary>通过反射构造带指定 ErrorNumber 的 SqlException（Microsoft.Data.SqlClient 无公共构造）。</summary>
    private static SqlException MakeSqlException(int number)
    {
        var errorCtor = typeof(SqlError).GetConstructor(
            BindingFlags.Instance | BindingFlags.NonPublic, null,
            new[] { typeof(int), typeof(byte), typeof(byte), typeof(string), typeof(string), typeof(string), typeof(int), typeof(uint), typeof(Exception) },
            null)!;
        var error = (SqlError)errorCtor.Invoke(new object?[]
            { number, (byte)0, (byte)16, "srv", "test error", "proc", 1, 0u, null })!;

        var collection = (SqlErrorCollection)Activator.CreateInstance(typeof(SqlErrorCollection), nonPublic: true)!;
        var add = typeof(SqlErrorCollection).GetMethod("Add", BindingFlags.Instance | BindingFlags.NonPublic)!;
        add.Invoke(collection, new object[] { error });

        var exCtor = typeof(SqlException).GetConstructor(
            BindingFlags.Instance | BindingFlags.NonPublic, null,
            new[] { typeof(string), typeof(SqlErrorCollection), typeof(Exception), typeof(Guid) }, null)!;
        return (SqlException)exCtor.Invoke(new object?[] { "test", collection, null, Guid.Empty })!;
    }
	[Fact]
	public async Task SpoolIndex_DiskReserveFull_RejectsNewBatchAndKeepsOld()
	{
		// AC-10：动态磁盘护栏触发时拒绝新批次、不删旧批次、不推进游标。
		var dir = NewDir();
		try
		{
			Directory.CreateDirectory(dir);
			// 已有 3 个旧批次文件
			for (var i = 0; i < 3; i++)
				await File.WriteAllTextAsync(Path.Combine(dir, $"2026080700000{i:D3}-{i:D6}.batch.json.gz"), "{}");

			// minFreeBytes 设为超大值 → 任何新写入都会被拒绝（卷可用空间远小于保留值）
			var store = new LocalSpoolStore(dir, minFreeBytes: long.MaxValue / 2, log: _ => { });
			Assert.Equal(3, store.Count);

			var ex = await Assert.ThrowsAsync<IOException>(
				() => store.WriteAsync("{\"batchId\":\"b1\",\"agentId\":\"t\",\"items\":[]}"));
			Assert.Contains("必须保留", ex.Message);

			// 旧批次完好（护栏不删旧数据）
			Assert.Equal(3, store.Count);
			Assert.Equal(3, store.Pending(10).Count());
		}
		finally { try { Directory.Delete(dir, true); } catch { } }
	}
}
