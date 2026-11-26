namespace Monitoring.Agent.Runtime;

/// <summary>Agent 日志处理与积压的线程安全快照，供本地日志和心跳上报。</summary>
internal sealed record AgentLogTelemetrySnapshot(
    long IisLinesProcessed,
    long IisBytesProcessed,
    long UlsLinesProcessed,
    long UlsBytesProcessed,
    long IisUnreadBytes,
    long UlsUnreadBytes,
    int IisCursorLagSeconds,
    int UlsCursorLagSeconds,
    DateTime UpdatedUtc);

internal sealed class AgentLogTelemetry
{
    private long _iisLines;
    private long _iisBytes;
    private long _ulsLines;
    private long _ulsBytes;
    private AgentLogTelemetrySnapshot _snapshot = new(0, 0, 0, 0, 0, 0, 0, 0, DateTime.UtcNow);

    public void RecordIis(int lines, long bytes)
    {
        if (lines > 0) Interlocked.Add(ref _iisLines, lines);
        if (bytes > 0) Interlocked.Add(ref _iisBytes, bytes);
    }

    public void RecordUls(int lines, long bytes)
    {
        if (lines > 0) Interlocked.Add(ref _ulsLines, lines);
        if (bytes > 0) Interlocked.Add(ref _ulsBytes, bytes);
    }

    public void UpdateBacklog(long iisUnreadBytes, long ulsUnreadBytes, int iisLagSeconds, int ulsLagSeconds)
    {
        Volatile.Write(ref _snapshot, new AgentLogTelemetrySnapshot(
            Interlocked.Read(ref _iisLines),
            Interlocked.Read(ref _iisBytes),
            Interlocked.Read(ref _ulsLines),
            Interlocked.Read(ref _ulsBytes),
            Math.Max(0, iisUnreadBytes),
            Math.Max(0, ulsUnreadBytes),
            Math.Max(0, iisLagSeconds),
            Math.Max(0, ulsLagSeconds),
            DateTime.UtcNow));
    }

    public AgentLogTelemetrySnapshot Snapshot => Volatile.Read(ref _snapshot);
}
