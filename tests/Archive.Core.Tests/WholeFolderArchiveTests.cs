using Archive.Core.Models;
using Archive.Core.Scan;

namespace Archive.Core.Tests;

/// <summary>
/// 现场口径对齐（2026-09-19）：**文件夹策略不设条件 = 整目录归档**。
/// 用户明确要求："在该目录中设定条件，如果设置了就按条件扫描，如果没设置就是整个目录需要归档"。
/// 同时保留护栏：整站（无文件夹）不设条件仍然不归档，避免一条策略无差别删源。
/// </summary>
public class WholeFolderArchiveTests
{
    private static readonly DateTime Now = new(2026, 9, 19, 0, 0, 0, DateTimeKind.Utc);

    private static SharePointFileInfo File(string url, long length = 2 * 1024 * 1024, int ageDays = 30)
        => new()
        {
            SiteUrl = "https://sp/sites/A",
            ServerRelativeUrl = url,
            FileName = url.Substring(url.LastIndexOf('/') + 1),
            Length = length,
            ModifiedUtc = Now.AddDays(-ageDays),
            CreatedUtc = Now.AddDays(-ageDays)
        };

    private static ArchivePolicySpec Policy(string? folder, Action<ArchivePolicySpec>? tweak = null)
    {
        var p = new ArchivePolicySpec
        {
            ScopeSiteUrl = "https://sp/sites/A",
            FolderServerRelativeUrl = folder,
            ExcludeProtected = true,
            ExcludeSystemPaths = true,
            RecentModifyGuardDays = 7
        };
        tweak?.Invoke(p);
        return p;
    }

    private static string? Eval(SharePointFileInfo f, ArchivePolicySpec p) => FastScanMatcher.Evaluate(f, p, Now);

    [Fact]
    public void FolderScope_NoConditions_ArchivesWholeFolder()
    {
        var p = Policy("/sites/A/Shared Documents/cold");
        Assert.NotNull(Eval(File("/sites/A/Shared Documents/cold/a.bin"), p));
        Assert.NotNull(Eval(File("/sites/A/Shared Documents/cold/sub/deep.bin"), p));   // 子目录也算
        Assert.Null(Eval(File("/sites/A/Shared Documents/other/b.bin"), p));            // 目录外不算
    }

    [Fact]
    public void WholeSite_NoConditions_StillDoesNotArchive()
    {
        var p = Policy(null);
        Assert.Null(Eval(File("/sites/A/Shared Documents/a.bin"), p));
        Assert.Null(Eval(File("/sites/A/whatever/b.bin"), p));
    }

    [Fact]
    public void FolderScope_WithConditions_StillAppliesConditions()
    {
        var p = Policy("/sites/A/Shared Documents/cold", x => x.MinFileSizeBytes = 5 * 1024 * 1024);
        Assert.NotNull(Eval(File("/sites/A/Shared Documents/cold/big.bin", 6 * 1024 * 1024), p));
        Assert.Null(Eval(File("/sites/A/Shared Documents/cold/small.bin", 1 * 1024 * 1024), p));   // 条件优先
    }

    [Fact]
    public void FolderScope_NoConditions_HardExclusionsStillWin()
    {
        var p = Policy("/sites/A/Shared Documents/cold");
        // 系统路径：即使"整目录归档"，_catalogs / Forms / ~$ 锁文件也必须排除（归档会删源）
        Assert.Null(Eval(File("/sites/A/Shared Documents/cold/_catalogs/x.bin"), p));
        Assert.Null(Eval(File("/sites/A/Shared Documents/cold/Forms/AllItems.aspx"), p));
        Assert.Null(Eval(File("/sites/A/Shared Documents/cold/~$a.docx"), p));
        // 近 7 天修改保护
        Assert.Null(Eval(File("/sites/A/Shared Documents/cold/fresh.bin", ageDays: 2), p));
    }

    [Fact]
    public void FolderScope_NoConditions_ExcludePathsStillWin()
    {
        var p = Policy("/sites/A/Shared Documents/cold", x => x.ExcludePaths.Add("keep"));
        Assert.Null(Eval(File("/sites/A/Shared Documents/cold/keep/important.bin"), p));
        Assert.NotNull(Eval(File("/sites/A/Shared Documents/cold/other.bin"), p));
    }
}
