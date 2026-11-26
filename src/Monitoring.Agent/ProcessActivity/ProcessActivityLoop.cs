using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Monitoring.Agent.Config;
using Monitoring.Domain.Collection;
using Monitoring.Domain.ProcessActivity;

namespace Monitoring.Agent.ProcessActivity;

/// <summary>Resource sampling, SQL delivery and short captures never share the IIS log loop.</summary>
internal sealed class ProcessActivityLoop
{
    private readonly AgentOptions _agent;
    private readonly ProcessActivityOptions _options;
    private readonly ILogger _log;
    private readonly ModuleSupervisor _supervisor;
    private readonly Func<string, bool> _enabled;
    private readonly Func<bool> _defer;
    private readonly string _root, _helper;
    private readonly ConcurrentQueue<ActivityRequest> _requests = new();
    private ProcessActivitySnapshot? _latest;
    private int _manualOutstanding;
    private string _captureState = "Starting";
    private ProcessCaptureBudget _budget = new();
    private bool _budgetReadable = true;
    private sealed class CleanupUnavailableException(string reason) : Exception(reason);
    private sealed record Pending(Guid SessionId, int ProcessId, long StartUtcTicks, string Mode,
        DateTime StartedUtc, Guid? RequestId, Guid? LeaseId);

    internal ProcessActivityLoop(AgentOptions agent, ILogger log, ModuleSupervisor supervisor,
        Func<string, bool> enabled, Func<bool> defer)
    {
        _agent = agent; _options = agent.ProcessActivity; _log = log; _supervisor = supervisor;
        _enabled = enabled; _defer = defer;
        _root = Path.Combine(agent.SpoolDirectory, "process-activity");
        _helper = Path.Combine(AppContext.BaseDirectory, "Diagnostics", "Monitoring.Diagnostics.Host.exe");
    }

    internal async Task RunAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) { await Task.Delay(Timeout.Infinite, ct); return; }
        // A configuration/directory failure affects this feature, not the Agent's existing collectors.
        while (!ct.IsCancellationRequested)
        {
            try { await RunCoreAsync(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Process activity unavailable; retrying in 60 seconds");
                await Task.Delay(TimeSpan.FromSeconds(60), ct);
            }
        }
    }

    private async Task RunCoreAsync(CancellationToken ct)
    {
        _options.Validate();
        Directory.CreateDirectory(_root);
        var budgetPath = Path.Combine(_root, "budget.json");
        try
        {
            if (File.Exists(budgetPath))
            {
                if (new FileInfo(budgetPath).Length > 65536) throw new InvalidDataException("Budget ledger too large");
                var entries = JsonSerializer.Deserialize<ProcessCaptureReservation[]>(File.ReadAllText(budgetPath), ProcessActivitySqlClient.Json)
                    ?? throw new InvalidDataException("Budget ledger is null");
                if (entries.Length > 128 || entries.Any(x => x.Seconds is < 5 or > 30 || x.Identity.ProcessId <= 4))
                    throw new InvalidDataException("Invalid budget ledger");
                _budget = new(entries);
            }
            _budgetReadable = true;
        }
        catch (Exception ex)
        {
            _budgetReadable = false;
            _log.LogWarning(ex, "Process capture disabled: cannot verify persisted resource budget");
        }
        _captureState = await CleanupAsync() == null ? "Idle" : "CleanupUnavailable";
        RecoverInterrupted();
        var sql = new ProcessActivitySqlClient(_agent);
        var sampler = new ProcessSampler(_options.ToPressureOptions());
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var delivery = DeliverAsync(sql, linked.Token);
        Task capture = Task.CompletedTask;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var monitoring = _enabled("ProcessMonitoring");
                await _supervisor.RunAsync("ProcessActivity", monitoring && _enabled("ProcessActivity"), () =>
                {
                    if (!File.Exists(_helper)) throw new FileNotFoundException("Diagnostic helper missing");
                    if (!_budgetReadable) throw new InvalidDataException("Capture budget unavailable");
                    if (Volatile.Read(ref _captureState) == "CleanupUnavailable") throw new InvalidOperationException("Diagnostic cleanup unavailable");
                    return Task.CompletedTask;
                });
                await _supervisor.RunAsync("ProcessMonitoring", monitoring, () =>
                {
                    if (_defer()) return Task.CompletedTask;
                    var collected = sampler.Collect(_enabled("ProcessActivity") ? Volatile.Read(ref _captureState) : "ModuleDisabled");
                    Volatile.Write(ref _latest, collected.Snapshot);
                    if (capture.IsCompleted)
                    {
                        if (_requests.TryDequeue(out var request))
                            capture = CaptureAsync(new(request.ProcessId, request.StartUtcTicks), request.Mode, request, ct);
                        else if (_enabled("ProcessActivity"))
                        {
                            var candidate = collected.Candidates.OrderByDescending(x => x.CpuPercent)
                                .ThenByDescending(x => x.GrowthBytesPerSecond).FirstOrDefault(x =>
                                    !_budget.Entries.Any(e => e.Identity == x.Identity &&
                                        e.StartedUtc > DateTime.UtcNow.AddMinutes(-_options.CooldownMinutes)));
                            if (candidate != null) capture = CaptureAsync(candidate.Identity, candidate.Mode, null, ct);
                        }
                    }
                    return Task.CompletedTask;
                });
                // Drain a previously leased request when monitoring is subsequently disabled.
                if ((!monitoring || _defer()) && capture.IsCompleted && _requests.TryDequeue(out var disabledRequest))
                    capture = CaptureAsync(new(disabledRequest.ProcessId, disabledRequest.StartUtcTicks), disabledRequest.Mode, disabledRequest, ct);
                if (delivery.IsCompleted) await delivery; // propagate unexpected delivery failure for isolated retry
                await Task.Delay(TimeSpan.FromSeconds(_options.SampleSeconds), ct);
            }
        }
        finally
        {
            linked.Cancel();
            try { await capture; } catch (OperationCanceledException) { }
            try { await delivery; } catch (OperationCanceledException) { }
        }
    }

    private async Task DeliverAsync(ProcessActivitySqlClient sql, CancellationToken ct)
    {
        long sequence = -1;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var latest = Volatile.Read(ref _latest);
                if (latest != null && latest.Sequence != sequence && latest.ObservedUtc >= DateTime.UtcNow.AddMinutes(-8))
                {
                    await sql.ExecuteAsync("Latest", JsonSerializer.Serialize(latest, ProcessActivitySqlClient.Json), null, null, null, ct);
                    sequence = latest.Sequence;
                }
                foreach (var file in Directory.EnumerateFiles(_root, "*.ready.json").OrderBy(x => x).Take(4))
                {
                    (string Json, Guid Session, Guid? Request, Guid? Lease) result;
                    try { result = await ProcessActivitySpool.ReadResultAsync(file, ct); }
                    catch (Exception ex) when (ProcessActivitySpool.IsCorrupt(ex))
                    {
                        ProcessActivitySpool.Quarantine(file);
                        _log.LogWarning("Invalid diagnostic spool file quarantined: {File}", Path.GetFileName(file));
                        continue;
                    }
                    try { await sql.ExecuteAsync("Result", result.Json, result.Session, result.Request, result.Lease, ct); }
                    catch (Microsoft.Data.SqlClient.SqlException ex) when (ex.Number is 51202 or 51204 or 51205 or 51206)
                    {
                        ProcessActivitySpool.Quarantine(file);
                        _log.LogWarning("Diagnostic result rejected by identity/format validation; quarantined {File}, SQL {Number}", Path.GetFileName(file), ex.Number);
                        continue;
                    }
                    File.Delete(file); // only after idempotent commit acknowledgement
                }
                if (_enabled("ProcessMonitoring") && _enabled("ProcessActivity") && !_defer() &&
                    Volatile.Read(ref _captureState) != "Capturing" &&
                    Interlocked.CompareExchange(ref _manualOutstanding, 1, 0) == 0)
                {
                    try
                    {
                        var request = await sql.ExecuteAsync("Claim", null, null, null, null, ct);
                        if (request != null) _requests.Enqueue(request);
                        else Volatile.Write(ref _manualOutstanding, 0);
                    }
                    catch { Volatile.Write(ref _manualOutstanding, 0); throw; }
                }
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Process activity delivery delayed; latest snapshot coalesces and diagnostic results remain in bounded spool");
                await Task.Delay(TimeSpan.FromSeconds(30), ct);
            }
        }
    }

    private bool HasSpoolCapacity()
    {
        var files = new DirectoryInfo(_root).EnumerateFiles().Take(260).ToArray();
        return files.Length < 128 && files.Sum(x => x.Length) < 62L * 1024 * 1024 &&
            new DriveInfo(Path.GetPathRoot(_root)!).AvailableFreeSpace >= 512L * 1024 * 1024;
    }

    private async Task CaptureAsync(ProcessIdentity identity, string mode, ActivityRequest? request, CancellationToken ct)
    {
        var pending = new Pending(Guid.NewGuid(), identity.ProcessId, identity.StartUtcTicks, mode,
            DateTime.UtcNow, request?.Id, request?.LeaseId);
        var stem = Path.Combine(_root, pending.SessionId.ToString("N"));
        var raw = stem + ".raw.json";
        Process? child = null;
        var started = false;
        try
        {
            string? reason = !_enabled("ProcessMonitoring") || !_enabled("ProcessActivity") ? "ModuleDisabled"
                : _defer() ? "AgentResourcePressure" : !_budgetReadable ? "BudgetUnavailable"
                : !File.Exists(_helper) ? "HelperMissing" : !HasSpoolCapacity() ? "SpoolFull" : null;
            if (reason == null)
            {
                using var target = Process.GetProcessById(identity.ProcessId);
                if (target.StartTime.ToUniversalTime().Ticks != identity.StartUtcTicks || identity.ProcessId == Environment.ProcessId)
                    reason = "TargetIdentityChanged";
            }
            if (reason == null)
            {
                reason = _budget.TryReserve(identity, DateTime.UtcNow, _options.CaptureSeconds, request == null,
                    _options.CooldownMinutes, _options.MaximumAutomaticPerHour, _options.MaximumCaptureSecondsPerHour);
                if (reason == null)
                {
                    try { WriteAtomic(Path.Combine(_root, "budget.json"), JsonSerializer.SerializeToUtf8Bytes(_budget.Entries, ProcessActivitySqlClient.Json)); }
                    catch { _budgetReadable = false; throw; }
                }
            }
            if (reason != null)
            {
                Volatile.Write(ref _captureState, reason);
                if (request != null && HasSpoolCapacity()) SaveResult(stem, pending, new { status = "Skipped", reason });
                return;
            }
            var cleanupFailure = await CleanupAsync();
            if (cleanupFailure != null) throw new CleanupUnavailableException(cleanupFailure);
            WriteAtomic(stem + ".pending.json", JsonSerializer.SerializeToUtf8Bytes(pending, ProcessActivitySqlClient.Json));
            Volatile.Write(ref _captureState, "Capturing");
            using var self = Process.GetCurrentProcess();
            var psi = new ProcessStartInfo(_helper) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(_helper)! };
            foreach (var value in new[] { identity.ProcessId.ToString(CultureInfo.InvariantCulture),
                identity.StartUtcTicks.ToString(CultureInfo.InvariantCulture), _options.CaptureSeconds.ToString(CultureInfo.InvariantCulture), mode, raw,
                Environment.ProcessId.ToString(CultureInfo.InvariantCulture), self.StartTime.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture) })
                psi.ArgumentList.Add(value);
            child = Process.Start(psi) ?? throw new InvalidOperationException("Helper did not start");
            started = true;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(_options.CaptureSeconds + 20));
            await child.WaitForExitAsync(deadline.Token);
            if (!File.Exists(raw) || new FileInfo(raw).Length > 1024 * 1024)
                throw new InvalidDataException("Helper result missing or oversized");
            using var result = JsonDocument.Parse(await File.ReadAllTextAsync(raw, ct));
            var evidence = result.RootElement;
            if (evidence.GetProperty("processId").GetInt32() != identity.ProcessId ||
                evidence.GetProperty("processStartUtcTicks").GetInt64() != identity.StartUtcTicks)
                throw new InvalidDataException("Helper result identity mismatch");
            SaveResult(stem, pending, evidence);
            Volatile.Write(ref _captureState, child.ExitCode == 0 ? "Idle" : "Unavailable");
        }
        catch (Exception ex)
        {
            Volatile.Write(ref _captureState, "CaptureFailed");
            try { if (HasSpoolCapacity()) SaveResult(stem, pending, new { status = "Aborted", reason = ex is OperationCanceledException ? "DeadlineOrShutdown" : ex is CleanupUnavailableException ? ex.Message : ex.GetType().Name }); }
            catch (Exception storage) { _log.LogWarning(storage, "Cannot persist diagnostic failure; pending marker retained"); }
            _log.LogWarning(ex, "Short process capture ended without complete evidence");
        }
        finally
        {
            if (child != null)
            {
                try { if (!child.HasExited) { child.Kill(entireProcessTree: true); await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); } }
                catch (Exception ex) { _log.LogWarning(ex, "Could not confirm helper exit"); }
                child.Dispose();
            }
            try
            {
                if (started && await CleanupAsync() != null) Volatile.Write(ref _captureState, "CleanupUnavailable");
                if (!File.Exists(stem + ".pending.json")) File.Delete(raw);
            }
            catch (Exception ex) { _log.LogWarning(ex, "Diagnostic temporary file cleanup deferred"); }
            finally { if (request != null) Volatile.Write(ref _manualOutstanding, 0); }
        }
    }

    private async Task<string?> CleanupAsync()
    {
        if (!File.Exists(_helper)) return "CleanupHelperMissing";
        try
        {
            var failure = await ProcessDiagnosticCleanup.RunAsync(
                new ProcessStartInfo(_helper, "cleanup") { UseShellExecute = false, CreateNoWindow = true },
                TimeSpan.FromSeconds(5));
            if (failure != null) _log.LogWarning("Diagnostic session cleanup unavailable: {Reason}", failure);
            return failure;
        }
        catch (Exception ex) { _log.LogWarning(ex, "Diagnostic session cleanup unavailable"); return "CleanupFailure:" + ex.GetType().Name; }
    }

    private void RecoverInterrupted()
    {
        foreach (var file in Directory.EnumerateFiles(_root, "*.pending.json").Take(64))
        {
            Pending pending;
            try
            {
                if (new FileInfo(file).Length > 8192) throw new InvalidDataException("Invalid pending marker");
                pending = JsonSerializer.Deserialize<Pending>(File.ReadAllText(file), ProcessActivitySqlClient.Json)
                    ?? throw new InvalidDataException("Invalid pending marker");
                if (Path.GetFileName(file) != pending.SessionId.ToString("N") + ".pending.json")
                    throw new InvalidDataException("Pending marker identity mismatch");
            }
            catch (Exception ex) when (ProcessActivitySpool.IsCorrupt(ex))
            {
                ProcessActivitySpool.Quarantine(file);
                _log.LogWarning("Invalid diagnostic pending marker quarantined: {File}", Path.GetFileName(file));
                continue;
            }
            var stem = Path.Combine(_root, pending.SessionId.ToString("N"));
            if (!File.Exists(stem + ".ready.json")) SaveResult(stem, pending, new { status = "Aborted", reason = "AgentRestarted" });
            File.Delete(file);
            File.Delete(stem + ".raw.json");
        }
    }

    private static void SaveResult(string stem, Pending pending, object evidence)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { pending.SessionId, pending.ProcessId,
            pending.StartUtcTicks, pending.Mode, pending.StartedUtc, completedUtc = DateTime.UtcNow,
            pending.RequestId, pending.LeaseId, result = evidence }, ProcessActivitySqlClient.Json);
        if (bytes.Length > 1100 * 1024) throw new InvalidDataException("Result envelope too large");
        WriteAtomic(stem + ".ready.json", bytes);
        File.Delete(stem + ".pending.json");
    }

    private static void WriteAtomic(string path, byte[] bytes)
    {
        using (var stream = new FileStream(path + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None))
        { stream.Write(bytes); stream.Flush(flushToDisk: true); }
        File.Move(path + ".tmp", path, overwrite: true);
    }
}
