using System.Diagnostics;
using Monitoring.Agent.ProcessActivity;

namespace Monitoring.Api.Tests;

public sealed class ProcessDiagnosticCleanupTests
{
    [Theory]
    [InlineData(0, null)]
    [InlineData(3, "DiagnosticSessionBusy")]
    [InlineData(7, "CleanupExitCode:7")]
    public async Task RealChildExitPreservesCleanupOutcome(int exitCode, string? expected)
    {
        var start = PowerShell("exit " + exitCode);
        Assert.Equal(expected, await ProcessDiagnosticCleanup.RunAsync(start, TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task TimedOutChildIsConfirmedExitedBeforeReturning()
    {
        var marker = Path.Combine(Path.GetTempPath(), "spm-cleanup-" + Guid.NewGuid().ToString("N") + ".txt");
        try
        {
            var script = "[IO.File]::WriteAllText('" + marker.Replace("'", "''") + "',[string]$PID); Start-Sleep -Seconds 60";
            var result = await ProcessDiagnosticCleanup.RunAsync(PowerShell(script), TimeSpan.FromSeconds(5));
            Assert.Equal("CleanupTimedOut", result);
            Assert.True(File.Exists(marker), "Child must actually have started before the timeout.");
            var pid = int.Parse(await File.ReadAllTextAsync(marker));
            // GetProcessById fails for a terminated process; a still-running child is a test failure.
            Assert.Throws<ArgumentException>(() => Process.GetProcessById(pid));
        }
        finally { File.Delete(marker); }
    }

    private static ProcessStartInfo PowerShell(string script)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
            "WindowsPowerShell", "v1.0", "powershell.exe")) { UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-NonInteractive");
        start.ArgumentList.Add("-Command");
        start.ArgumentList.Add(script);
        return start;
    }
}
