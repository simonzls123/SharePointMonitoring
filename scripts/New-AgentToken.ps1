<#
.New-AgentToken.ps1 - generate a control-plane token for an Agent/SqlCollector (PRD 16.2).
Prints the raw token (to be placed in appsettings: Agent:Token / SqlCollector:ControlToken)
and either prints the SQL INSERT (default) or executes it when -Execute is given.
Token hash is SHA256 UTF8 hex lowercase, matching AgentAuthService.HashToken.
Usage:
  .\New-AgentToken.ps1 -AgentId WFE01 -ServerNodeId 5 -ServerRole WFE
  .\New-AgentToken.ps1 -AgentId WFE01 -ServerNodeId 5 -ServerRole WFE -Execute `
      -MonitoringSqlServer 192.0.2.6 -MonitoringSqlUser sa -MonitoringSqlPassword '***'
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][ValidatePattern('^[A-Za-z0-9._-]{1,100}$')][string]$AgentId,
    [Parameter(Mandatory = $true)][long]$ServerNodeId,
    [ValidateSet("WFE", "APP", "SEARCH", "SQL", "MONITOR")][string]$ServerRole = "WFE",
    [switch]$Execute,
    [string]$MonitoringSqlServer = "192.0.2.6",
    [string]$MonitoringSqlUser,
    [string]$MonitoringSqlPassword
)

$ErrorActionPreference = "Stop"

# 32 random bytes -> 64 hex chars token
$rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
$bytes = New-Object byte[] 32
$rng.GetBytes($bytes)
$token = [Convert]::ToHexString($bytes).ToLowerInvariant()
$hash = [Convert]::ToHexString([System.Security.Cryptography.SHA256]::Create().ComputeHash([Text.Encoding]::UTF8.GetBytes($token))).ToLowerInvariant()

$sql = @"
-- run against the Monitoring DB
IF NOT EXISTS (SELECT 1 FROM [dbo].[agent_token] WHERE [agent_id] = N'$AgentId')
    INSERT INTO [dbo].[agent_token] ([agent_id], [server_node_id], [token_hash], [server_role], [enabled], [created_at])
    VALUES (N'$AgentId', $ServerNodeId, N'$hash', N'$ServerRole', 1, SYSUTCDATETIME());
ELSE
    UPDATE [dbo].[agent_token] SET [token_hash] = N'$hash', [server_node_id] = $ServerNodeId, [enabled] = 1 WHERE [agent_id] = N'$AgentId';
"@

Write-Host "TOKEN (place in appsettings): $token"
Write-Host ""
Write-Host "SQL:"
Write-Host $sql

if ($Execute) {
    $cs = if ([string]::IsNullOrWhiteSpace($MonitoringSqlUser)) {
        "Server=$MonitoringSqlServer;Database=SharePointMonitoring;Integrated Security=True;TrustServerCertificate=True;Encrypt=False"
    } else {
        "Server=$MonitoringSqlServer;Database=SharePointMonitoring;User Id=$MonitoringSqlUser;Password=$MonitoringSqlPassword;TrustServerCertificate=True;Encrypt=False"
    }
    sqlcmd -S $MonitoringSqlServer -U $MonitoringSqlUser -P $MonitoringSqlPassword -d SharePointMonitoring -b -I -Q $sql
    if ($LASTEXITCODE -ne 0) { throw "Failed to insert token for $AgentId" }
    Write-Host "Token inserted into agent_token (agent_id=$AgentId, server_node_id=$ServerNodeId)."
}
