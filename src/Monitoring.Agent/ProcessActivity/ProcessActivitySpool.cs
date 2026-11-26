using System.Text.Json;

namespace Monitoring.Agent.ProcessActivity;

internal static class ProcessActivitySpool
{
    internal static async Task<(string Json, Guid Session, Guid? Request, Guid? Lease)> ReadResultAsync(string path, CancellationToken ct)
    {
        if (new FileInfo(path).Length > 1100 * 1024) throw new InvalidDataException("Oversized result spool file");
        var json = await File.ReadAllTextAsync(path, ct);
        using var document = JsonDocument.Parse(json);
        var envelope = document.RootElement;
        var session = envelope.GetProperty("sessionId").GetGuid();
        if (!Path.GetFileName(path).Equals(session.ToString("N") + ".ready.json", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Result filename does not match session identity");
        var request = envelope.GetProperty("requestId");
        var lease = envelope.GetProperty("leaseId");
        return (json, session, request.ValueKind == JsonValueKind.Null ? null : request.GetGuid(),
            lease.ValueKind == JsonValueKind.Null ? null : lease.GetGuid());
    }

    internal static bool IsCorrupt(Exception ex) => ex is JsonException or InvalidDataException or
        KeyNotFoundException or FormatException or InvalidOperationException;

    internal static void Quarantine(string path)
    {
        // Retained in the same bounded spool for inspection, never retried as a deliverable result.
        // It still counts towards the disk/file budget so failures cannot grow storage without limit.
        File.Move(path, path + ".quarantined", overwrite: true);
    }
}
