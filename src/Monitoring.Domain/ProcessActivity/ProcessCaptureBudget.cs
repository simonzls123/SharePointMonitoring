namespace Monitoring.Domain.ProcessActivity;

public sealed record ProcessCaptureReservation(ProcessIdentity Identity, DateTime StartedUtc, int Seconds, bool Automatic);

/// <summary>Reserve before launching; failed or interrupted captures still consume the budget.</summary>
public sealed class ProcessCaptureBudget
{
    private readonly List<ProcessCaptureReservation> _entries;
    public ProcessCaptureBudget(IEnumerable<ProcessCaptureReservation>? saved = null)
        => _entries = saved?.Take(129).ToList() ?? new();
    public IReadOnlyList<ProcessCaptureReservation> Entries => _entries.ToArray();

    public string? TryReserve(ProcessIdentity identity, DateTime utc, int seconds, bool automatic,
        int cooldownMinutes, int automaticPerHour, int secondsPerHour)
    {
        if (identity.ProcessId <= 4 || identity.StartUtcTicks <= 0 || seconds is < 5 or > 30 ||
            cooldownMinutes is < 1 or > 1440 || automaticPerHour is < 1 or > 12 || secondsPerHour is < 5 or > 120)
            throw new ArgumentOutOfRangeException(nameof(seconds));
        // A backward wall-clock jump must not reset protections.
        if (_entries.Any(x => x.StartedUtc > utc)) return "ClockMovedBackwards";
        _entries.RemoveAll(x => x.StartedUtc <= utc.AddMinutes(-Math.Max(60, cooldownMinutes)));
        if (_entries.Count >= 128) return "BudgetLedgerFull";
        if (_entries.Any(x => x.Identity == identity && x.StartedUtc > utc.AddMinutes(-cooldownMinutes)))
            return "ProcessCooldown";
        var hourly = _entries.Where(x => x.StartedUtc > utc.AddHours(-1)).ToArray();
        if (automatic && hourly.Count(x => x.Automatic) >= automaticPerHour) return "HourlyCaptureCount";
        if (hourly.Sum(x => x.Seconds) + seconds > secondsPerHour) return "HourlyCaptureSeconds";
        _entries.Add(new(identity, utc, seconds, automatic));
        return null;
    }
}
