<#
.Revoke-MonitoringSqlRights.ps1 - explicit SQL permission cleanup (DBA-run, total PRD v2 16.5).
Never part of normal uninstall: the same domain account may be shared by multiple instances.
Run this ONLY after confirming no other component still uses the principals.
Usage:
  .\Revoke-MonitoringSqlRights.ps1 -MonitoringSqlServer 192.0.2.6 -MonitoringSqlUser sa -MonitoringSqlPassword '***' `
      -AgentIds WFE01,APP01 -CollectorIds SQLCOLLECTOR-4 -WindowsPrincipal 'CONTOSO\svc_spmonitor'
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$MonitoringSqlServer,
    [string]$MonitoringSqlUser,
    [string]$MonitoringSqlPassword,
    [string[]]$AgentIds = @(),
    [string[]]$CollectorIds = @(),
    [string]$WindowsPrincipal
)

$ErrorActionPreference = "Stop"

$sql = "SET NOCOUNT ON;`n"
foreach ($agentId in $AgentIds) {
    $sql += @"
IF EXISTS (SELECT 1 FROM [dbo].[agent_sql_principal] WHERE [agent_id] = N'$agentId')
    DELETE FROM [dbo].[agent_sql_principal] WHERE [agent_id] = N'$agentId';
"@ + "`n"
}
foreach ($collectorId in $CollectorIds) {
    $sql += @"
IF EXISTS (SELECT 1 FROM [dbo].[sql_collector_principal] WHERE [collector_id] = N'$collectorId')
    DELETE FROM [dbo].[sql_collector_principal] WHERE [collector_id] = N'$collectorId';
"@ + "`n"
}
if ($WindowsPrincipal) {
    # domain login used for source-side reads; drop only if it has no remaining bindings
    $sql += @"
IF NOT EXISTS (SELECT 1 FROM [dbo].[agent_sql_principal] WHERE [principal_name] = N'$WindowsPrincipal')
   AND NOT EXISTS (SELECT 1 FROM [dbo].[sql_collector_principal] WHERE [principal_name] = N'$WindowsPrincipal')
BEGIN
    IF EXISTS (SELECT 1 FROM sys.database_principals WHERE name = N'$WindowsPrincipal')
        DROP USER [$WindowsPrincipal];
    IF EXISTS (SELECT 1 FROM sys.server_principals WHERE name = N'$WindowsPrincipal')
        DROP LOGIN [$WindowsPrincipal];
END
"@
}

Write-Host "Executing the following on $MonitoringSqlServer (Monitoring DB):"
Write-Host $sql
if ($MonitoringSqlUser) {
    sqlcmd -S $MonitoringSqlServer -U $MonitoringSqlUser -P $MonitoringSqlPassword -d SharePointMonitoring -b -I -Q $sql
} else {
    sqlcmd -S $MonitoringSqlServer -E -d SharePointMonitoring -b -I -Q $sql
}
if ($LASTEXITCODE -ne 0) { throw "Revoke failed (exit $LASTEXITCODE)" }
Write-Host "Revoke complete. Review the output; source-side grants (VIEW SERVER STATE) may need a final DROP LOGIN on the monitored instance if no longer shared."
