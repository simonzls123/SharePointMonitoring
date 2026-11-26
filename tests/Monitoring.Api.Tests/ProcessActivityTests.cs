using System.Data;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Monitoring.Api.Controllers;
using Monitoring.Infrastructure;

namespace Monitoring.Api.Tests;

public sealed class ProcessActivityTests
{
    [Fact]
    public async Task RealSql_IdentityFreshnessLeaseIdempotencyAndOperatorAuthorization()
    {
        var database = "SPM_Test_ProcessActivity_" + Guid.NewGuid().ToString("N");
        var cs = TestSqlServer.CreateDatabase(database);
        try
        {
            await Sql(cs, """
                CREATE TABLE dbo.server_node(id bigint PRIMARY KEY,agent_id nvarchar(100));
                CREATE TABLE dbo.agent_sql_principal(principal_name nvarchar(256) PRIMARY KEY,agent_id nvarchar(100),server_node_id bigint,enabled bit);
                CREATE ROLE monitoring_agent_ingest;
                EXEC('CREATE SCHEMA ingest');
                INSERT dbo.server_node VALUES(1,N'agent-one'),(2,N'agent-two');
                INSERT dbo.agent_sql_principal VALUES(ORIGINAL_LOGIN(),N'agent-one',1,1);
                """);
            var root = new DirectoryInfo(AppContext.BaseDirectory);
            while (root != null && !File.Exists(Path.Combine(root.FullName, "SharePointMonitoring.sln"))) root = root.Parent;
            var script = await File.ReadAllTextAsync(Path.Combine(root!.FullName, "sql", "68_process_activity.sql"));
            for (var repeat = 0; repeat < 2; repeat++)
                foreach (var batch in Regex.Split(script, @"^\s*GO\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase))
                    if (!string.IsNullOrWhiteSpace(batch)) await Sql(cs, batch);
            var now = DateTime.UtcNow;
            var ticks = now.AddHours(-1).Ticks;
            string Snapshot(DateTime observed, int sequence) => JsonSerializer.Serialize(new
            { observedUtc = observed, instanceId = "instance-one", sequence,
                items = new[] { new { processId = 1234, startUtcTicks = ticks.ToString(), cpuPercent = 40, privateBytes = 123456789 } } });
            await Invoke(cs, "Latest", Snapshot(now, 1));
            await Invoke(cs, "Latest", Snapshot(now, 1));
            Assert.Equal(1, await Scalar(cs, "SELECT COUNT(*) FROM dbo.process_activity_latest"));
            Assert.Equal(1, await Scalar(cs, "SELECT COUNT(*) FROM dbo.process_activity_history"));
            await Assert.ThrowsAsync<SqlException>(() => Invoke(cs, "Latest", Snapshot(now, 2), agent: "agent-two"));
            await Assert.ThrowsAsync<SqlException>(() => Invoke(cs, "Latest", Snapshot(now.AddMinutes(5), 2)));
            await Assert.ThrowsAsync<SqlException>(() => Invoke(cs, "Latest", Snapshot(now.AddHours(-1), 2)));

            await using var db = new MonitoringDbContext(new DbContextOptionsBuilder<MonitoringDbContext>()
                .UseSqlServer(cs, sql => sql.EnableRetryOnFailure()).UseSnakeCaseNamingConvention().Options);
            // Production startup uses the migration runner, which must coexist with self-recording scripts.
            var migrated = await SchemaMigrator.MigrateAsync(db, baselineThrough: "67");
            Assert.Contains("68_process_activity.sql", migrated);
            Assert.Empty(await SchemaMigrator.MigrateAsync(db, baselineThrough: "67"));
            Assert.Equal(1, await Scalar(cs, "SELECT COUNT(*) FROM schema_migration_history WHERE script_name=N'68_process_activity.sql'"));
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                { ["Monitoring:ProcessActivity:Operators:0"] = "DOMAIN\\operator" }).Build();
            var unprivilegedContext = new DefaultHttpContext();
            unprivilegedContext.Request.Headers["X-Role"] = "Viewer";
            unprivilegedContext.Request.Headers["X-User"] = "DOMAIN\\viewer";
            var unprivilegedController = new ProcessActivityController(db, config) { ControllerContext = new() { HttpContext = unprivilegedContext } };
            var request = new ProcessActivityCaptureRequest(1, 1234, ticks.ToString());
            var forbidden = Assert.IsType<ObjectResult>(await unprivilegedController.RequestCapture(request, default));
            Assert.Equal(403, forbidden.StatusCode);

            var operatorContext = new DefaultHttpContext();
            operatorContext.Request.Headers["X-Role"] = "Operator";
            operatorContext.Request.Headers["X-User"] = "DOMAIN\\operator";
            var controller = new ProcessActivityController(db, config) { ControllerContext = new() { HttpContext = operatorContext } };
            Assert.IsType<ConflictObjectResult>(await controller.RequestCapture(request with { StartUtcTicks = (ticks + 1).ToString() }, default));
            Assert.IsType<AcceptedResult>(await controller.RequestCapture(request, default));
            Assert.IsType<ConflictObjectResult>(await controller.RequestCapture(request, default));

            var claims = await Task.WhenAll(Claim(cs), Claim(cs));
            var claimed = Assert.Single(claims.Where(x => x.HasValue))!.Value;
            var session = Guid.NewGuid();
            var envelope = JsonSerializer.Serialize(new { sessionId = session, processId = 1234, startUtcTicks = ticks,
                mode = "Auto", startedUtc = now, completedUtc = DateTime.UtcNow,
                requestId = claimed.Id, leaseId = claimed.Lease, result = new { status = "Completed" } });
            await Assert.ThrowsAsync<SqlException>(() => Invoke(cs, "Result", envelope, session, claimed.Id, Guid.NewGuid()));
            await Invoke(cs, "Result", envelope, session, claimed.Id, claimed.Lease);
            await Invoke(cs, "Result", envelope, session, claimed.Id, claimed.Lease);
            Assert.Equal(1, await Scalar(cs, "SELECT COUNT(*) FROM dbo.process_activity_result"));
            Assert.Equal(1, await Scalar(cs, "SELECT COUNT(*) FROM dbo.process_activity_request WHERE status=N'Completed'"));
            Assert.IsType<OkObjectResult>(await controller.Results(1, ct: default));
            Assert.IsType<OkObjectResult>(await controller.Result(session, default));
            Assert.IsType<OkObjectResult>(await controller.History(1, 1234, ticks.ToString(), ct: default));
            await Sql(cs, "UPDATE dbo.agent_sql_principal SET enabled=0");
            await Assert.ThrowsAsync<SqlException>(() => Invoke(cs, "Latest", Snapshot(DateTime.UtcNow, 3)));
        }
        finally { TestSqlServer.DropDatabase(database); }
    }

    private static async Task Sql(string cs, string sql)
    { await using var c = new SqlConnection(cs); await c.OpenAsync(); await using var cmd = new SqlCommand(sql, c); await cmd.ExecuteNonQueryAsync(); }
    private static async Task<int> Scalar(string cs, string sql)
    { await using var c = new SqlConnection(cs); await c.OpenAsync(); await using var cmd = new SqlCommand(sql, c); return Convert.ToInt32(await cmd.ExecuteScalarAsync()); }
    private static SqlCommand Command(SqlConnection c, string op, string? payload, Guid? session, Guid? request, Guid? lease, string agent)
    {
        var cmd = new SqlCommand("ingest.usp_process_activity_v1", c) { CommandType = CommandType.StoredProcedure };
        cmd.Parameters.AddWithValue("@agent_id", agent); cmd.Parameters.AddWithValue("@operation", op);
        cmd.Parameters.Add("@payload", SqlDbType.NVarChar, -1).Value = (object?)payload ?? DBNull.Value;
        cmd.Parameters.Add("@session_id", SqlDbType.UniqueIdentifier).Value = (object?)session ?? DBNull.Value;
        cmd.Parameters.Add("@request_id", SqlDbType.UniqueIdentifier).Value = (object?)request ?? DBNull.Value;
        cmd.Parameters.Add("@lease_id", SqlDbType.UniqueIdentifier).Value = (object?)lease ?? DBNull.Value;
        return cmd;
    }
    private static async Task Invoke(string cs, string op, string? payload, Guid? session = null, Guid? request = null, Guid? lease = null, string agent = "agent-one")
    { await using var c = new SqlConnection(cs); await c.OpenAsync(); await using var cmd = Command(c, op, payload, session, request, lease, agent); await cmd.ExecuteNonQueryAsync(); }
    private static async Task<(Guid Id, Guid Lease)?> Claim(string cs)
    {
        await using var c = new SqlConnection(cs); await c.OpenAsync();
        await using var cmd = Command(c, "Claim", null, null, null, null, "agent-one");
        await using var reader = await cmd.ExecuteReaderAsync();
        return await reader.ReadAsync() ? (reader.GetGuid(0), reader.GetGuid(4)) : null;
    }
}
