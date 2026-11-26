namespace Monitoring.SqlCollector.Collectors;

/// <summary>活跃请求/会话（来自 sys.dm_exec_requests + sessions）。</summary>
public readonly record struct BlockingSession(
    int SessionId, int BlockingSessionId, string? DatabaseName, long WaitTimeMs, string? WaitType,
    string? HostName, string? LoginName, string? ProgramName);

/// <summary>一条阻塞关系（含递归找到的根阻塞会话）。</summary>
public readonly record struct BlockingChainResult(
    int BlockedSessionId, int BlockingSessionId, int RootBlockingSessionId,
    string? DatabaseName, long WaitTimeMs, string? WaitType);

/// <summary>按数据库聚合的阻塞概况。</summary>
public readonly record struct DbBlockingSummary(string? DatabaseName, int BlockedSessions, long MaxBlockingMs);

/// <summary>
/// 阻塞链构建（设计文档 7.3.5）。
/// 找出被阻塞会话，递归定位最上游根阻塞会话，计算链最大等待，并按数据库聚合。
/// </summary>
public sealed class BlockingChainBuilder
{
    public IReadOnlyList<BlockingChainResult> BuildChains(IEnumerable<BlockingSession> sessions)
    {
        var list = sessions as IList<BlockingSession> ?? sessions.ToList();
        var map = new Dictionary<int, BlockingSession>();
        foreach (var s in list) map[s.SessionId] = s;

        var results = new List<BlockingChainResult>();
        foreach (var s in list)
        {
            if (s.BlockingSessionId == 0) continue;
            var root = FindRoot(s.SessionId, map);
            results.Add(new BlockingChainResult(s.SessionId, s.BlockingSessionId, root, s.DatabaseName, s.WaitTimeMs, s.WaitType));
        }
        return results;
    }

    public IReadOnlyList<DbBlockingSummary> AggregateByDatabase(IEnumerable<BlockingChainResult> chains)
        => chains.GroupBy(c => c.DatabaseName)
            .Select(g => new DbBlockingSummary(g.Key, g.Count(), g.Max(x => x.WaitTimeMs)))
            .ToList();

    /// <summary>沿 blocking_session_id 向上回溯，返回最上游未被阻塞的会话；带环保护。</summary>
    public static int FindRoot(int sessionId, IReadOnlyDictionary<int, BlockingSession> map)
    {
        var visited = new HashSet<int> { sessionId };
        var current = sessionId;

        while (map.TryGetValue(current, out var node) && node.BlockingSessionId != 0)
        {
            var next = node.BlockingSessionId;
            if (!visited.Add(next))
                return next; // 检测到环，返回当前阻塞者
            current = next;
        }
        return current;
    }
}
