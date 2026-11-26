namespace Monitoring.Agent.Collectors;

/// <summary>
/// ULS 首次发现策略：最近配置窗口内从头回补，更旧文件从末尾建游标；已有游标绝不重定位。
/// </summary>
internal static class UlsLogInitialReadPolicy
{
    internal readonly record struct Selection(
        UlsLogCursor Cursor,
        bool SkippedHistoricalContent,
        long SkippedBytes);

    internal static Selection Select(
        string filePath,
        UlsLogCursor? existingCursor,
        DateTime nowUtc,
        int lookbackDays)
    {
        if (existingCursor != null)
            return new Selection(existingCursor, false, 0);

        var info = new FileInfo(filePath);
        var outsideLookback = lookbackDays > 0 && info.LastWriteTimeUtc < nowUtc.AddDays(-lookbackDays);
        if (!outsideLookback)
            return new Selection(new UlsLogCursor { LogFile = filePath }, false, 0);

        return new Selection(
            new UlsLogCursor
            {
                LogFile = filePath,
                Position = info.Length,
                LastReadUtc = nowUtc,
                LastRecordUtc = info.LastWriteTimeUtc
            },
            true,
            info.Length);
    }
}
