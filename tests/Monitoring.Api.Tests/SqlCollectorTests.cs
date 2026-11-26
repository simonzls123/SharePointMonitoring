using Monitoring.SqlCollector.Collectors;

namespace Monitoring.Api.Tests;

public class BlockingChainBuilderTests
{
    private readonly BlockingChainBuilder _builder = new();

    private static BlockingSession S(int id, int blockedBy, string db, long waitMs = 0)
        => new(id, blockedBy, db, waitMs, "LCK_M_X", "WFE01", "sp_farm", "App");

    [Fact]
    public void BuildChains_FindsRootBlocker()
    {
        var sessions = new[] { S(53, 52, "DB1", 5000), S(52, 51, "DB1", 3000), S(51, 0, "DB1") };
        var chains = _builder.BuildChains(sessions);

        Assert.Equal(2, chains.Count);
        Assert.All(chains, c => Assert.Equal(51, c.RootBlockingSessionId));
    }

    [Fact]
    public void AggregateByDatabase_CountsAndMaxWait()
    {
        var sessions = new[] { S(53, 52, "DB1", 5000), S(52, 51, "DB1", 3000), S(51, 0, "DB1") };
        var chains = _builder.BuildChains(sessions);
        var summary = _builder.AggregateByDatabase(chains);

        var db1 = Assert.Single(summary);
        Assert.Equal("DB1", db1.DatabaseName);
        Assert.Equal(2, db1.BlockedSessions);
        Assert.Equal(5000, db1.MaxBlockingMs);
    }

    [Fact]
    public void FindRoot_HandlesCycleWithoutInfiniteLoop()
    {
        var map = new Dictionary<int, BlockingSession> { [1] = S(1, 2, "DB1"), [2] = S(2, 1, "DB1") };
        var root = BlockingChainBuilder.FindRoot(1, map);
        Assert.True(root == 1 || root == 2);
    }
}

public class FileIoLatencyCalculatorTests
{
    private readonly FileIoLatencyCalculator _calc = new();

    private static FileIoSample F(string name, long reads, long readStall, long writes, long writeStall)
        => new("DB1", "ROWS", name, reads, readStall, writes, writeStall, 1024);

    [Fact]
    public void Compute_DeltaLatency()
    {
        var prev = new Dictionary<string, FileIoSample> { ["d.mdf"] = F("d.mdf", 100, 1000, 50, 500) };
        var cur = new[] { F("d.mdf", 110, 1300, 60, 600) };

        var result = _calc.Compute(cur, prev);
        var io = Assert.Single(result);
        Assert.Equal(30, io.ReadLatencyMs);
        Assert.Equal(10, io.WriteLatencyMs);
        Assert.False(io.ResetDetected);
    }

    [Fact]
    public void Compute_FirstSample_ZeroLatency()
    {
        var result = _calc.Compute(new[] { F("d.mdf", 100, 1000, 50, 500) }, previous: null);
        Assert.Equal(0, result[0].ReadLatencyMs);
    }

    [Fact]
    public void Compute_DetectsReset()
    {
        var prev = new Dictionary<string, FileIoSample> { ["d.mdf"] = F("d.mdf", 1000, 50000, 500, 20000) };
        var cur = new[] { F("d.mdf", 5, 100, 2, 50) };
        var result = _calc.Compute(cur, prev);
        Assert.True(result[0].ResetDetected);
        Assert.Equal(0, result[0].ReadLatencyMs);
    }
}
