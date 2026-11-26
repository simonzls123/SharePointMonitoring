using Archive.Core.Models;
using Archive.Core.Scan;

namespace Archive.Core.Tests;

/// <summary>
/// PRD v3 R4/R5：FastScan（内容库直读）的 SQL 约束、路径还原与命中判定。
/// 这些断言保护的是"生产验证过的扫描语义不被误改"（Mover 版 AllDocs 查询）。
/// </summary>
public class FastScanTests
{
    private static readonly DateTime Now = new(2026, 5, 31, 0, 0, 0, DateTimeKind.Utc);
    private const long MB = 1024 * 1024;

    [Fact]
    public void FastScanSql_KeepsVerifiedFilters()
    {
        var sql = FastScanSql.Text;

        Assert.Contains("FROM AllDocs", sql);
        Assert.Contains("WITH(NOLOCK)", sql);
        Assert.Contains("DeleteTransactionId = 0x", sql);                 // 排除回收站/已删除
        Assert.Contains("Level = 1", sql);                                // 只取已发布版本
        Assert.Contains("DirName >= @Root AND DirName < @RootNext", sql); // 前缀范围扫描（非 keyset 分页）
        Assert.Contains("DirName NOT LIKE '%/Forms'", sql);               // 排除列表表单目录
        Assert.Contains("tp_Flags & 0x0000000000000100", sql);            // 排除隐藏/系统列表
        Assert.Contains("a.DirName NOT LIKE '%/[_]%'", sql);              // 系统目录前置过滤（实测必需）
        Assert.Contains("a.LeafName NOT LIKE '~$%'", sql);                // Office 锁文件前置过滤
        Assert.Contains("ORDER BY DirName, LeafName, Level", sql);
        Assert.DoesNotContain("OFFSET", sql);                             // 不用分页游标（会让索引 seek 失效）
        Assert.DoesNotContain("DELETE ", sql);
        Assert.DoesNotContain("UPDATE ", sql);
    }

    [Theory]
    [InlineData(1, 0, false)]   // 默认不分片：SQL 原样（既有行为不变）
    [InlineData(0, 0, false)]   // 非法分片数按不分片处理（保守）
    [InlineData(2, 0, true)]
    [InlineData(2, 1, true)]
    [InlineData(3, 5, true)]    // 越界分片号按取模归一，SQL 仍只出现一次谓词
    public void FastScanSql_WithShard_OnlyAddsStableShardPredicate(int shardCount, int shardIndex, bool sharded)
    {
        var sql = FastScanSql.WithShard(shardCount, shardIndex);
        if (!sharded)
        {
            Assert.Equal(FastScanSql.Text, sql);
            return;
        }
        // 分片谓词必须：① 挂在已存在的别名 a 上；② 用 CHECKSUM(DirName,LeafName) 保证行归属稳定；
        // ③ 用 (x % n + n) % n 做负数保护（ABS(int.MinValue) 会溢出报错）。
        Assert.Contains("CHECKSUM(a.DirName, a.LeafName)", sql);
        Assert.Contains("AND ((CHECKSUM(a.DirName, a.LeafName) % @ShardCount + @ShardCount) % @ShardCount) = @ShardIndex", sql);
        // 分片谓词必须在 ORDER BY **之前**：追加到末尾会变成 "ORDER BY … AND …"（真机现象：每轮 FastScan 行=0、候选=0）
        Assert.True(sql.IndexOf("CHECKSUM(a.DirName, a.LeafName)", StringComparison.Ordinal)
                    < sql.IndexOf("ORDER BY DirName, LeafName, Level", StringComparison.Ordinal));
        // 去掉分片谓词后应当逐字等于原 SQL（除分片外语义零改动）
        Assert.Equal(FastScanSql.Text, System.Text.RegularExpressions.Regex.Replace(sql,
            @"\r?\n  AND \(\(CHECKSUM\(a\.DirName, a\.LeafName\) % @ShardCount \+ @ShardCount\) % @ShardCount\) = @ShardIndex  -- 扫描分片 \d+/\d+", ""));
        // 原有关键过滤条件一个都不能丢
        Assert.Contains("DeleteTransactionId = 0x", sql);
        Assert.Contains("Level = 1", sql);
        Assert.Contains("ORDER BY DirName, LeafName, Level", sql);
    }

    [Theory]
    [InlineData("sites/a", "sites/b")]
    [InlineData("sites/az", "sites/a{")]
    [InlineData("sites/a/", "sites/b")]     // 先去尾斜杠再对末位字符 +1
    [InlineData("", "/")]
    public void FastScanSql_NextPrefix_ComputesRangeUpperBound(string input, string expected)
        => Assert.Equal(expected, FastScanSql.NextPrefix(input));

    [Theory]
    [InlineData("https://sp/sites/A", "sites/A/Shared Documents", "a.zip", "/sites/A/Shared Documents/a.zip")]
    [InlineData("https://sp/sites/A", "Shared Documents", "a.zip", "/sites/A/Shared Documents/a.zip")]
    [InlineData("https://sp/sites/A", null, "a.zip", "/sites/A/a.zip")]
    [InlineData("https://sp/", "sites/A/Docs", "a.zip", "/sites/A/Docs/a.zip")]
    [InlineData("https://sp/sites/A", "sites/A//Docs//", "a.zip", "/sites/A/Docs/a.zip")]
    public void FastScanPath_ComposesServerRelativeUrl(string site, string? dir, string leaf, string expected)
        => Assert.Equal(expected, FastScanPath.Compose(site, dir, leaf));

    [Fact]
    public void FastScanPath_EmptyLeaf_ReturnsEmpty()
        => Assert.Equal(string.Empty, FastScanPath.Compose("https://sp/sites/A", "sites/A", "  "));

    private static ArchivePolicySpec Spec(long maxBytes = 0, long minBytes = 0) => new()
    {
        PolicyId = 7,
        ScopeSiteUrl = "https://sp/sites/A",
        FolderServerRelativeUrl = "/sites/A",
        LastModifiedDays = 180,
        MinFileSizeBytes = minBytes,
        MaxFileSizeBytes = maxBytes,
        ExcludeProtected = true,
        ExcludeSystemPaths = true,
        RecentModifyGuardDays = 0
    };

    [Fact]
    public void FastScanMatcher_SkipsFolders_SystemPaths_AndNonMatchingFiles()
    {
        var webId = Guid.NewGuid();
        var rows = new List<FastScanRow>
        {
            new() { DirName = "sites/A", LeafName = "folder", Type = 1, ModifiedUtc = Now.AddDays(-400) },
            new() { DirName = "sites/A/_catalogs/masterpage", LeafName = "system.zip", Type = 0, Length = 60 * MB, ModifiedUtc = Now.AddDays(-400) },
            new() { DirName = "sites/A/Lists/Announcements/Attachments/3", LeafName = "note.zip", Type = 0, Length = 60 * MB, ModifiedUtc = Now.AddDays(-400) },
            new() { DirName = "sites/A/Shared Documents", LeafName = "keep.zip", Type = 0, Length = 60 * MB, ModifiedUtc = Now.AddDays(-400) },
            new() { DirName = "sites/A/Shared Documents", LeafName = "small.zip", Type = 0, Length = 1 * MB, ModifiedUtc = Now.AddDays(-400) },
            new() { DirName = "sites/A/Shared Documents", LeafName = "recent.zip", Type = 0, Length = 60 * MB, ModifiedUtc = Now.AddDays(-10) }
        };

        var hits = FastScanMatcher.Filter("https://sp/sites/A", webId, rows, Spec(minBytes: 10 * MB), Now);

        var only = Assert.Single(hits);
        Assert.Equal("/sites/A/Shared Documents/keep.zip", only.File.ServerRelativeUrl);
        Assert.Equal("keep.zip", only.File.FileName);
        Assert.Equal(60 * MB, only.File.Length);
        Assert.Contains("大于", only.Reason);
    }

    [Fact]
    public void Evaluate_AppliesMaxFileSize()
    {
        var file = new SharePointFileInfo
        {
            SiteUrl = "https://sp/sites/A",
            ServerRelativeUrl = "/sites/A/Shared Documents/huge.zip",
            FileName = "huge.zip",
            Length = 60 * MB,
            ModifiedUtc = Now.AddDays(-400),
            CreatedUtc = Now.AddDays(-800)
        };

        Assert.Null(FastScanMatcher.Evaluate(file, Spec(maxBytes: 50 * MB), Now));      // 超过上限 → 不归档
        Assert.NotNull(FastScanMatcher.Evaluate(file, Spec(maxBytes: 100 * MB), Now));  // 未超上限 → 命中
    }

    [Fact]
    public void Evaluate_AppliesCreatedDays()
    {
        var file = new SharePointFileInfo
        {
            SiteUrl = "https://sp/sites/A",
            ServerRelativeUrl = "/sites/A/Shared Documents/new.zip",
            FileName = "new.zip",
            Length = 60 * MB,
            ModifiedUtc = Now.AddDays(-400),
            CreatedUtc = Now.AddDays(-30)
        };
        var spec = new ArchivePolicySpec
        {
            ScopeSiteUrl = "https://sp/sites/A", FolderServerRelativeUrl = "/sites/A",
            LastModifiedDays = 180, CreatedDays = 365, ExcludeProtected = true, ExcludeSystemPaths = true,
            RecentModifyGuardDays = 0
        };

        Assert.Null(FastScanMatcher.Evaluate(file, spec, Now));    // 创建仅 30 天 < 365 天 → 不归档

        file.CreatedUtc = Now.AddDays(-400);
        Assert.NotNull(FastScanMatcher.Evaluate(file, spec, Now));
    }
}
