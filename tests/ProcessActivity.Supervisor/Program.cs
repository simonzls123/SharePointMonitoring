using System.Diagnostics;
using Monitoring.Agent.Runtime;

// Integration harness: mirror the production Agent's enclosing 10% / 3 GiB Job.
if (args.Length != 6 || !Path.IsPathFullyQualified(args[0])) return 2;
using var limit = WindowsJobObjectResourceLimiter.Apply(3072, 10);
using var self = Process.GetCurrentProcess();
var start = new ProcessStartInfo(args[0]) { UseShellExecute = false, CreateNoWindow = true };
foreach (var arg in args.Skip(1)) start.ArgumentList.Add(arg);
start.ArgumentList.Add(Environment.ProcessId.ToString());
start.ArgumentList.Add(self.StartTime.ToUniversalTime().Ticks.ToString());
using var child = Process.Start(start) ?? throw new InvalidOperationException("Helper failed to start");
try { await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(50)); return child.ExitCode; }
finally { if (!child.HasExited) { child.Kill(); await child.WaitForExitAsync(); } }
