using Microsoft.Extensions.Options;

namespace DocPreview;

/// <summary>
/// 工作目录（PRD §5 的 cache/convert、temp/、logs/）。
/// 所有路径都可配置，默认相对内容根；目录不存在时自动创建。
/// </summary>
public sealed class WorkDirs
{
    public string ConvertCache { get; }
    public string TempRoot { get; }
    public string SourceRoot { get; }
    public string RepairCache { get; }

    public WorkDirs(IOptions<ConversionOptions> conversion, IWebHostEnvironment env)
    {
        ConvertCache = Root(env, conversion.Value.CacheRoot);
        TempRoot = Root(env, conversion.Value.TempRoot);
        SourceRoot = Path.Combine(TempRoot, "source");
        RepairCache = Path.Combine(ConvertCache, "repair");
        foreach (var dir in new[] { ConvertCache, TempRoot, SourceRoot, RepairCache })
            System.IO.Directory.CreateDirectory(dir);
    }

    private static string Root(IWebHostEnvironment env, string configured) =>
        Path.IsPathRooted(configured) ? configured : Path.Combine(env.ContentRootPath, configured);

    /// <summary>会话临时工作目录：temp/source/{token}/</summary>
    public string SessionDir(string token) => Path.Combine(SourceRoot, token);

    /// <summary>清掉超过 <paramref name="olderThan"/> 的孤儿工作目录（进程崩溃留下的）。</summary>
    public void CleanOrphans(TimeSpan olderThan)
    {
        try
        {
            var cutoff = DateTime.Now - olderThan;
            foreach (var dir in System.IO.Directory.EnumerateDirectories(SourceRoot))
            {
                try
                {
                    if (System.IO.Directory.GetLastWriteTime(dir) < cutoff)
                        System.IO.Directory.Delete(dir, recursive: true);
                }
                catch { /* 正在被使用就跳过 */ }
            }
        }
        catch { /* 清理失败不影响服务 */ }
    }
}
