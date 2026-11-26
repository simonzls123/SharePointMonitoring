using Monitoring.Domain.ProcessActivity;

namespace Monitoring.Domain.Tests;

public class ProcessCaptureBudgetTests
{
    private static readonly DateTime Now = new(2026, 10, 21, 0, 0, 0, DateTimeKind.Utc);
    [Fact]
    public void RestartPreservesCooldownAndPidReuseIsDifferentIdentity()
    {
        var budget = new ProcessCaptureBudget();
        Assert.Null(budget.TryReserve(new(100, 1), Now, 20, true, 10, 4, 120));
        var restarted = new ProcessCaptureBudget(budget.Entries);
        Assert.Equal("ProcessCooldown", restarted.TryReserve(new(100, 1), Now.AddMinutes(1), 20, false, 10, 4, 120));
        Assert.Null(restarted.TryReserve(new(100, 2), Now.AddMinutes(1), 20, true, 10, 4, 120));
    }
    [Fact]
    public void ManualRequestsCannotBypassTotalTimeBudget()
    {
        var budget = new ProcessCaptureBudget();
        for (var i = 0; i < 4; i++)
            Assert.Null(budget.TryReserve(new(100 + i, 1), Now, 30, false, 10, 4, 120));
        Assert.Equal("HourlyCaptureSeconds", budget.TryReserve(new(200, 1), Now, 5, false, 10, 4, 120));
        Assert.Null(budget.TryReserve(new(200, 1), Now.AddHours(1), 5, false, 10, 4, 120));
    }
    [Fact]
    public void AutomaticCountLimitDoesNotConsumeDeniedReservation()
    {
        var budget = new ProcessCaptureBudget();
        for (var i = 0; i < 4; i++)
            Assert.Null(budget.TryReserve(new(100 + i, 1), Now, 5, true, 10, 4, 120));
        Assert.Equal("HourlyCaptureCount", budget.TryReserve(new(200, 1), Now, 5, true, 10, 4, 120));
        Assert.Equal(4, budget.Entries.Count);
        Assert.Null(budget.TryReserve(new(200, 1), Now, 5, false, 10, 4, 120));
    }
    [Fact]
    public void ClockRollbackFailsClosed()
    {
        var budget = new ProcessCaptureBudget(new[] { new ProcessCaptureReservation(new(100, 1), Now, 20, true) });
        Assert.Equal("ClockMovedBackwards", budget.TryReserve(new(200, 1), Now.AddSeconds(-1), 20, true, 10, 4, 120));
    }
}
