using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Monitoring.Agent.Config;
using Monitoring.Agent.ProcessActivity;
using Monitoring.Domain.Collection;
using Xunit.Abstractions;

namespace Monitoring.Api.Tests;

public sealed class ProcessActivityDeliveryRecoveryTests(ITestOutputHelper output)
{
    [Fact]
    public async Task RealLoop_RetainsResultsDuringSqlFailure_KeepsSampling_RecoversWithoutDuplicates()
    {
        Assert.True(OperatingSystem.IsWindows(), "This integration test exercises the Windows process sampler.");
        // This test must never start a trace or stop a trace owned by an installed Agent.
        Assert.False(File.Exists(Path.Combine(AppContext.BaseDirectory, "Diagnostics", "Monitoring.Diagnostics.Host.exe")));
        var database = "SPM_Test_ActivityRecovery_" + Guid.NewGuid().ToString("N");
        var cs = TestSqlServer.CreateDatabase(database);
        var root = Path.Combine(Path.GetTempPath(), "spm-activity-recovery-" + Guid.NewGuid().ToString("N"));
        var spool = Path.Combine(root, "process-activity");
        using var stop = new CancellationTokenSource();
        Task? running = null;
        try
        {
            await Sql(cs, """
                CREATE TABLE dbo.server_node(id bigint PRIMARY KEY,agent_id nvarchar(100));
                CREATE TABLE dbo.agent_sql_principal(principal_name nvarchar(256) PRIMARY KEY,agent_id nvarchar(100),server_node_id bigint,enabled bit);
                CREATE ROLE monitoring_agent_ingest;
                EXEC('CREATE SCHEMA ingest');
                INSERT dbo.server_node VALUES(1,N'recovery-agent');
                INSERT dbo.agent_sql_principal VALUES(ORIGINAL_LOGIN(),N'recovery-agent',1,1);
                """);
            var repository = new DirectoryInfo(AppContext.BaseDirectory);
            while (repository != null && !File.Exists(Path.Combine(repository.FullName, "SharePointMonitoring.sln"))) repository = repository.Parent;
            Assert.NotNull(repository);
            var migration = await File.ReadAllTextAsync(Path.Combine(repository.FullName, "sql", "68_process_activity.sql"));
            foreach (var batch in Regex.Split(migration, @"^\s*GO\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase))
                if (!string.IsNullOrWhiteSpace(batch)) await Sql(cs, batch);
            // Only the throwaway database fails writes; production connectivity and permissions stay untouched.
            await Sql(cs, """
                CREATE TRIGGER dbo.test_reject_activity_result ON dbo.process_activity_result AFTER INSERT AS
                BEGIN
                    THROW 50001, N'Injected isolated diagnostic delivery failure', 1;
                END;
                """);

            Directory.CreateDirectory(spool);
            var session = Guid.NewGuid();
            var ready = Path.Combine(spool, session.ToString("N") + ".ready.json");
            var corrupt = Path.Combine(spool, "00000000000000000000000000000000.ready.json");
            var now = DateTime.UtcNow;
            var envelope = JsonSerializer.Serialize(new
            {
                sessionId = session, processId = 1234, startUtcTicks = now.AddHours(-1).Ticks,
                mode = "Auto", startedUtc = now, completedUtc = now,
                requestId = (Guid?)null, leaseId = (Guid?)null, result = new { status = "Completed" }
            });
            await File.WriteAllTextAsync(corrupt, "{interrupted-write");
            await File.WriteAllTextAsync(ready, envelope);
            var logger = new FailureObserver();
            var supervisor = new ModuleSupervisor();
            var options = new AgentOptions
            {
                AgentId = "recovery-agent", SpoolDirectory = root, SqlConnectionString = cs,
                RequireSecureSqlTransport = false, RequireIntegratedSqlSecurity = false,
                ProcessActivity = new() { AllowCapture = false }
            };
            var loop = new ProcessActivityLoop(options, logger, supervisor,
                module => module == "ProcessMonitoring", () => false);
            running = loop.RunAsync(stop.Token);
            await logger.Failed.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.True(File.Exists(ready));
            Assert.Equal(envelope, await File.ReadAllTextAsync(ready));
            Assert.True(File.Exists(corrupt + ".quarantined"));
            Assert.False(File.Exists(corrupt));
            Assert.Equal(0, await Count(cs, "SELECT COUNT(*) FROM dbo.process_activity_result"));
            output.WriteLine("Injected SQL 50001 observed; transaction rolled back; original result retained; corrupt file quarantined.");

            var failureTime = DateTime.UtcNow;
            await Until(() => Task.FromResult(supervisor.Snapshot("ProcessMonitoring")?.LastSuccessUtc > failureTime.AddSeconds(5)),
                running, TimeSpan.FromSeconds(18));
            Assert.True(File.Exists(ready));
            Assert.Equal(0, await Count(cs, "SELECT COUNT(*) FROM dbo.process_activity_result"));
            output.WriteLine("Windows process sampling advanced during the SQL retry backoff.");

            await Sql(cs, "DROP TRIGGER dbo.test_reject_activity_result");
            var recovery = Stopwatch.StartNew();
            await Until(async () => !File.Exists(ready) && await Count(cs, "SELECT COUNT(*) FROM dbo.process_activity_result") == 1,
                running, TimeSpan.FromSeconds(45));
            Assert.Equal(1, await Count(cs, "SELECT COUNT(*) FROM dbo.process_activity_latest WHERE observed_utc>DATEADD(second,-15,SYSUTCDATETIME())"));
            output.WriteLine($"SQL delivery recovered in {recovery.Elapsed.TotalSeconds:F1}s; one result committed and fresh process snapshot delivered.");

            // Model an acknowledgement lost after commit: the same session is retried from durable storage.
            await File.WriteAllTextAsync(ready + ".tmp", envelope);
            File.Move(ready + ".tmp", ready);
            await Until(() => Task.FromResult(!File.Exists(ready)), running, TimeSpan.FromSeconds(15));
            Assert.Equal(1, await Count(cs, "SELECT COUNT(*) FROM dbo.process_activity_result"));
            Assert.True(File.Exists(corrupt + ".quarantined"));
            output.WriteLine("Duplicate session replay acknowledged and removed; persisted result count remains exactly one.");
        }
        finally
        {
            stop.Cancel();
            try { if (running != null) await running.WaitAsync(TimeSpan.FromSeconds(10)); }
            finally
            {
                TestSqlServer.DropDatabase(database);
                if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            }
        }
    }

    private static async Task Until(Func<Task<bool>> condition, Task running, TimeSpan timeout)
    {
        var elapsed = Stopwatch.StartNew();
        while (!await condition())
        {
            if (running.IsCompleted) { await running; Assert.Fail("Diagnostic loop stopped before recovery."); }
            Assert.True(elapsed.Elapsed < timeout, "Diagnostic recovery condition timed out.");
            await Task.Delay(200);
        }
    }

    private static async Task Sql(string cs, string sql)
    {
        await using var connection = new SqlConnection(cs);
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<int> Count(string cs, string sql)
    {
        await using var connection = new SqlConnection(cs);
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    private sealed class FailureObserver : ILogger
    {
        internal TaskCompletionSource Failed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (exception is SqlException { Number: 50001 }) Failed.TrySetResult();
        }
    }
}
