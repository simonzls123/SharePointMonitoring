namespace Monitoring.SqlCollector.Collectors;

/// <summary>死锁事件(来自 system_health Extended Events)。</summary>
public readonly record struct DeadlockEvent(
    DateTime EventTimeUtc, string? DatabaseName, int VictimProcess, string? Application, string? HostName, string? InputBuffer);

/// <summary>TempDB 使用情况快照。</summary>
public readonly record struct TempDbUsage(
    DateTime CollectTimeUtc,
    long TotalSizeBytes,
    long UsedBytes,
    long VersionStoreBytes,
    long UserObjectsBytes,
    long InternalObjectsBytes,
    decimal UsedPercent);

/// <summary>备份历史(来自 msdb.dbo.backupset)。</summary>
public readonly record struct BackupRecord(
    string DatabaseName,
    DateTime BackupStart,
    DateTime BackupFinish,
    int DurationMinutes,
    string Type,        // D=Full, L=Log, I=Diff
    long BackupSize,
    long? CompressedSize);

/// <summary>死锁解析(设计文档 7.3.6)。XML 来自 system_health XE,xml_deadlock_report 类型。</summary>
public sealed class DeadlockParser
{
    /// <summary>从 system_health 的 ring_buffer XML 解析死锁事件。</summary>
    public IReadOnlyList<DeadlockEvent> Parse(string deadlockXml)
    {
        if (string.IsNullOrWhiteSpace(deadlockXml)) return Array.Empty<DeadlockEvent>();
        try
        {
            var doc = System.Xml.Linq.XDocument.Parse(deadlockXml);
            var result = new List<DeadlockEvent>();
            foreach (var ev in doc.Descendants("event"))
            {
                if (ev.Attribute("name")?.Value != "xml_deadlock_report") continue;
                var ts = ev.Attribute("timestamp")?.Value;
                var deadlock = ev.Descendants("deadlock").FirstOrDefault();
                if (deadlock == null) continue;

                var victim = deadlock.Element("victim-list")?.Element("victimProcess")?.Attribute("id")?.Value ?? "";
                // R4：按 victim id 精确匹配 process，而非取第一个（总 PRD v2：真实 victim、完整 XML）。
                var process = deadlock.Descendants("process")
                    .FirstOrDefault(p => !string.IsNullOrEmpty(victim) && p.Attribute("id")?.Value == victim)
                    ?? (string.IsNullOrEmpty(victim) ? deadlock.Descendants("process").FirstOrDefault() : null);
                var dbName = process?.Attribute("currentdb")?.Value;
                var app = process?.Attribute("clientapp")?.Value;
                var host = process?.Attribute("hostname")?.Value;
                var input = process?.Element("inputbuf")?.Value?.Trim();
                if (input?.Length > 4000) input = input.Substring(0, 4000);

                result.Add(new DeadlockEvent(
                    ParseTs(ts),
                    dbName,
                    HashCode.Combine(victim) & 0x7fffffff,
                    app,
                    host,
                    input));
            }
            return result;
        }
        catch
        {
            return Array.Empty<DeadlockEvent>();
        }
    }

    private static DateTime ParseTs(string? ts)
        => DateTime.TryParse(ts, null, System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var v)
            ? v
            : DateTime.UtcNow;
}

/// <summary>TempDB 使用率计算(设计文档 7.3.10)。</summary>
public sealed class TempDbCalculator
{
    /// <summary>从 sys.dm_db_file_space_usage / sys.master_files 行集计算 TempDB 总用量与各类对象用量。</summary>
    public TempDbUsage Compute(long totalPages, long unallocatedPages, long versionStorePages,
        long userObjectPages, long internalObjectPages, int pageSizeBytes = 8192)
    {
        var total = totalPages * pageSizeBytes;
        var used = (totalPages - unallocatedPages) * pageSizeBytes;
        var pct = total > 0 ? Math.Round((decimal)used / total * 100, 2) : 0;
        return new TempDbUsage(
            DateTime.UtcNow,
            total,
            used,
            versionStorePages * pageSizeBytes,
            userObjectPages * pageSizeBytes,
            internalObjectPages * pageSizeBytes,
            pct);
    }
}

/// <summary>备份历史指标(设计文档 7.3.11)。计算每个库的最近一次备份耗时与窗口。</summary>
public sealed class BackupHistoryAggregator
{
    /// <summary>取每个数据库最近一次完整备份(type='D')的耗时。</summary>
    public Dictionary<string, int> LatestFullBackupDuration(IEnumerable<BackupRecord> records)
    {
        return records
            .Where(r => string.Equals(r.Type, "D", StringComparison.OrdinalIgnoreCase))
            .GroupBy(r => r.DatabaseName)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(r => r.BackupFinish).First().DurationMinutes);
    }

    /// <summary>判断库是否在 N 小时内有日志备份。</summary>
    public bool HasLogBackupWithin(IEnumerable<BackupRecord> records, string dbName, TimeSpan window, DateTime nowUtc)
    {
        var threshold = nowUtc - window;
        return records.Any(r =>
            r.DatabaseName == dbName &&
            string.Equals(r.Type, "L", StringComparison.OrdinalIgnoreCase) &&
            r.BackupFinish.ToUniversalTime() >= threshold);
    }
}
