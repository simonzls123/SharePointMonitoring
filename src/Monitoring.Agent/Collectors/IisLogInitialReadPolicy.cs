namespace Monitoring.Agent.Collectors;

/// <summary>
/// IIS 日志首次发现策略：已有游标继续增量读取；没有游标时只回读配置窗口内的文件，
/// 更旧文件从当前文件末尾建立游标，避免首次部署回灌全部历史。
/// </summary>
internal static class IisLogInitialReadPolicy
{
    internal readonly record struct Selection(
        IisLogCursor Cursor,
        bool SkippedHistoricalContent,
        long SkippedBytes);

    internal static Selection Select(
        string filePath,
        IisLogCursor? existingCursor,
        DateTime nowUtc,
        int lookbackDays)
    {
        if (existingCursor != null)
            return new Selection(existingCursor, false, 0);

        var info = new FileInfo(filePath);
        var lastWriteUtc = info.LastWriteTimeUtc;
        var logRecencyUtc = ResolveLogRecencyUtc(info, lastWriteUtc);
        var outsideLookback = lookbackDays > 0 && logRecencyUtc < nowUtc.AddDays(-lookbackDays);
        if (!outsideLookback)
        {
            return new Selection(
                new IisLogCursor { LogFile = filePath },
                false,
                0);
        }

        return new Selection(
            new IisLogCursor
            {
                LogFile = filePath,
                Position = info.Length,
                LastReadUtc = nowUtc
            },
            true,
            info.Length);
    }

    /// <summary>
    /// 标准 IIS W3C 文件名以 yyMMdd 结尾（例如 u_ex260806.log）。优先用日志日期判断，
    /// 防止旧日志被复制/杀毒扫描后 LastWriteTime 变新而意外触发历史回灌；非标准文件名回退到 LastWriteTimeUtc。
    /// 返回当天最后一刻，使“最近 3 天”按滚动 72 小时窗口包含边界日中仍落在窗口内的记录。
    /// </summary>
    private static DateTime ResolveLogRecencyUtc(FileInfo info, DateTime fallbackUtc)
    {
        var stem = Path.GetFileNameWithoutExtension(info.Name);
        if (stem.Length < 6) return fallbackUtc;

        var suffix = stem.AsSpan(stem.Length - 6);
        if (!int.TryParse(suffix[..2], out var year)
            || !int.TryParse(suffix.Slice(2, 2), out var month)
            || !int.TryParse(suffix.Slice(4, 2), out var day))
            return fallbackUtc;

        try
        {
            var logDateUtc = new DateTime(2000 + year, month, day, 0, 0, 0, DateTimeKind.Utc);
            return logDateUtc.AddDays(1).AddTicks(-1);
        }
        catch (ArgumentOutOfRangeException)
        {
            return fallbackUtc;
        }
    }
}
