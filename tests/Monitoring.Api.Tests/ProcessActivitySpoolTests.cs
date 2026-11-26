using System.Text.Json;
using Monitoring.Agent.ProcessActivity;

namespace Monitoring.Api.Tests;

public sealed class ProcessActivitySpoolTests
{
    [Fact]
    public async Task CorruptAndMismatchedResultsAreQuarantinedWithoutBlockingValidEvidence()
    {
        var root = Path.Combine(Path.GetTempPath(), "spm-spool-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var good = Guid.NewGuid();
            var goodPath = Path.Combine(root, good.ToString("N") + ".ready.json");
            var badPath = Path.Combine(root, Guid.NewGuid().ToString("N") + ".ready.json");
            var mismatch = Path.Combine(root, Guid.NewGuid().ToString("N") + ".ready.json");
            var json = JsonSerializer.Serialize(new { sessionId = good, requestId = (Guid?)null, leaseId = (Guid?)null });
            await File.WriteAllTextAsync(goodPath, json);
            await File.WriteAllTextAsync(badPath, "{interrupted-write");
            await File.WriteAllTextAsync(mismatch, json);
            var delivered = new List<Guid>();
            foreach (var path in new[] { badPath, mismatch, goodPath })
            {
                try { delivered.Add((await ProcessActivitySpool.ReadResultAsync(path, default)).Session); }
                catch (Exception ex) when (ProcessActivitySpool.IsCorrupt(ex)) { ProcessActivitySpool.Quarantine(path); }
            }
            Assert.Equal(new[] { good }, delivered);
            Assert.Single(Directory.GetFiles(root, "*.ready.json"));
            Assert.Equal(2, Directory.GetFiles(root, "*.quarantined").Length);
            Assert.Equal(3, Directory.GetFiles(root).Length); // rejected evidence remains counted against storage budget
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
