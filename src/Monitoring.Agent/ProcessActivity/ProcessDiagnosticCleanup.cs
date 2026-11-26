using System.Diagnostics;

namespace Monitoring.Agent.ProcessActivity;

/// <summary>Bound the cleanup child lifetime and preserve actionable, credential-free failure reasons.</summary>
internal static class ProcessDiagnosticCleanup
{
    internal static async Task<string?> RunAsync(ProcessStartInfo start, TimeSpan timeout)
    {
        using var process = Process.Start(start);
        if (process == null) return "CleanupStartFailed";
        try { await process.WaitForExitAsync().WaitAsync(timeout); }
        catch (TimeoutException)
        {
            // Wait for termination as well as requesting it: another capture must not race this child.
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (TimeoutException) { return "CleanupTerminationUnconfirmed"; }
            return "CleanupTimedOut";
        }
        return process.ExitCode switch
        {
            0 => null,
            3 => "DiagnosticSessionBusy",
            var code => "CleanupExitCode:" + code.ToString(System.Globalization.CultureInfo.InvariantCulture)
        };
    }
}
