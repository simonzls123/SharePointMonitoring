using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Monitoring.Agent.Config;

namespace Monitoring.Agent.ProcessActivity;

internal sealed record ActivityRequest(Guid Id, int ProcessId, long StartUtcTicks, string Mode, Guid LeaseId);

/// <summary>Separate bounded data/control lane. SQL identity is resolved by ORIGINAL_LOGIN in the procedure.</summary>
internal sealed class ProcessActivitySqlClient
{
    private readonly string _connectionString;
    private readonly string _agentId;
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    internal ProcessActivitySqlClient(AgentOptions options)
    {
        // Reuse the normal writer's transport policy validation, including TLS and integrated authentication.
        _ = new Upload.SqlStoredProcedureUploadClient(options.SqlConnectionString!, options.AgentId,
            requireSecureTransport: options.RequireSecureSqlTransport,
            requireIntegratedSecurity: options.RequireIntegratedSqlSecurity);
        var builder = new SqlConnectionStringBuilder(options.SqlConnectionString)
        { ApplicationName = "SharePointMonitoring.ProcessActivity", ConnectTimeout = 5, MaxPoolSize = 2 };
        _connectionString = builder.ConnectionString;
        _agentId = options.AgentId;
    }

    internal async Task<ActivityRequest?> ExecuteAsync(string operation, string? payload, Guid? sessionId,
        Guid? requestId, Guid? leaseId, CancellationToken ct)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(ct);
        await using var command = new SqlCommand("ingest.usp_process_activity_v1", connection)
        { CommandType = CommandType.StoredProcedure, CommandTimeout = 5 };
        command.Parameters.Add("@agent_id", SqlDbType.NVarChar, 100).Value = _agentId;
        command.Parameters.Add("@operation", SqlDbType.NVarChar, 20).Value = operation;
        command.Parameters.Add("@payload", SqlDbType.NVarChar, -1).Value = (object?)payload ?? DBNull.Value;
        command.Parameters.Add("@session_id", SqlDbType.UniqueIdentifier).Value = (object?)sessionId ?? DBNull.Value;
        command.Parameters.Add("@request_id", SqlDbType.UniqueIdentifier).Value = (object?)requestId ?? DBNull.Value;
        command.Parameters.Add("@lease_id", SqlDbType.UniqueIdentifier).Value = (object?)leaseId ?? DBNull.Value;
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (operation != "Claim" || !await reader.ReadAsync(ct)) return null;
        return new(reader.GetGuid(0), reader.GetInt32(1), reader.GetInt64(2), reader.GetString(3), reader.GetGuid(4));
    }
}
