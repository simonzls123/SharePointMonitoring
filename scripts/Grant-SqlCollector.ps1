<#
.SYNOPSIS
    Grants one Monitoring.SqlCollector Windows identity its two separate least-privilege roles.
.DESCRIPTION
    Read plane on the monitored SQL instance: VIEW SERVER STATE only. No VIEW ANY DATABASE,
    CONNECT ANY DATABASE, VIEW ANY DEFINITION, sysadmin, or database role is granted here.
    Database-scoped metrics are limited by existing access and HAS_DBACCESS filtering.

    Write plane on SharePointMonitoring DB: membership in monitoring_sql_collector_ingest only,
    plus an ORIGINAL_LOGIN() binding to one SQL server_node. No table DML/db_datawriter/db_owner.

    Run sql/27_sqlcollector_direct_sql_ingest.sql on the Monitoring DB before this script.
.EXAMPLE
    .\Grant-SqlCollector.ps1 -SourceSqlServer SQL01 -MonitoringSqlServer SQLMON01 `
      -SqlServerId 4 -WindowsPrincipal 'CONTOSO\svc_spmonitor_sql'
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$SourceSqlServer,
    [Parameter(Mandatory = $true)][string]$MonitoringSqlServer,
    [ValidatePattern('^[A-Za-z0-9_]+$')][string]$MonitoringDatabase = 'SharePointMonitoring',
    [Parameter(Mandatory = $true)][ValidateRange(1, [long]::MaxValue)][long]$SqlServerId,
    [ValidatePattern('^[A-Za-z0-9._-]{1,100}$')][string]$CollectorId,
    [Parameter(Mandatory = $true)][ValidatePattern('^[A-Za-z0-9._-]+\\[A-Za-z0-9._$-]+$')][string]$WindowsPrincipal,
    # R1-7: control-plane heartbeat token (agent_token, agentId=CollectorId). Omit for offline deployment (no heartbeat).
    [string]$AgentTokenPlain
)

$ErrorActionPreference = 'Stop'
$sqlcmd = (Get-Command sqlcmd.exe -ErrorAction Stop).Source
if ([string]::IsNullOrWhiteSpace($CollectorId)) { $CollectorId = "SQLCOLLECTOR-$SqlServerId" }

$createLoginSql = @'
SET NOCOUNT ON;
DECLARE @principal sysname = N'$(CollectorPrincipal)';
IF NOT EXISTS (SELECT 1 FROM sys.server_principals WHERE [name] = @principal)
BEGIN
    DECLARE @createLogin nvarchar(max) = N'CREATE LOGIN ' + QUOTENAME(@principal) + N' FROM WINDOWS';
    EXEC(@createLogin);
END;
'@

& $sqlcmd -S $SourceSqlServer -d master -E -b -I `
    -v "CollectorPrincipal=$WindowsPrincipal" -Q $createLoginSql
if ($LASTEXITCODE -ne 0) { throw "Failed to create/verify source login $WindowsPrincipal" }

$grantReadSql = @'
SET NOCOUNT ON;
DECLARE @principal sysname = N'$(CollectorPrincipal)';
-- sysadmin already has VIEW SERVER STATE implicitly; SQL Server refuses GRANT on self/admin.
IF IS_SRVROLEMEMBER(N'sysadmin', @principal) <> 1
   AND NOT EXISTS (SELECT 1 FROM sys.server_permissions
                   WHERE [grantee_principal_id] = SUSER_ID(@principal) AND [permission_name] = N'VIEW SERVER STATE')
BEGIN
    DECLARE @grantSql nvarchar(max) = N'GRANT VIEW SERVER STATE TO ' + QUOTENAME(@principal);
    EXEC(@grantSql);
END;
SELECT p.[name] AS [principal_name], perm.[permission_name], perm.[state_desc],
       IS_SRVROLEMEMBER(N'sysadmin', p.[name]) AS [is_sysadmin]
FROM sys.server_principals p
LEFT JOIN sys.server_permissions perm ON perm.[grantee_principal_id] = p.[principal_id]
WHERE p.[name] = @principal AND (perm.[permission_name] = N'VIEW SERVER STATE' OR perm.[permission_name] IS NULL);
'@

& $sqlcmd -S $SourceSqlServer -d master -E -b -I `
    -v "CollectorPrincipal=$WindowsPrincipal" -Q $grantReadSql
if ($LASTEXITCODE -ne 0) { throw "Failed to grant VIEW SERVER STATE on $SourceSqlServer" }

& $sqlcmd -S $MonitoringSqlServer -d master -E -b -I `
    -v "CollectorPrincipal=$WindowsPrincipal" -Q $createLoginSql
if ($LASTEXITCODE -ne 0) { throw "Failed to create/verify Monitoring DB login $WindowsPrincipal" }

$grantWriteSql = @'
SET NOCOUNT ON;
SET XACT_ABORT ON;
DECLARE @principal sysname = N'$(CollectorPrincipal)';
DECLARE @collectorId nvarchar(100) = N'$(CollectorId)';
DECLARE @serverNodeId bigint = TRY_CONVERT(bigint, N'$(SqlServerId)');

IF OBJECT_ID(N'[ingest].[usp_ingest_sql_collector_batch_v1]', N'P') IS NULL
    THROW 51360, N'请先应用 sql/27_sqlcollector_direct_sql_ingest.sql', 1;
IF NOT EXISTS (SELECT 1 FROM [dbo].[server_node] WHERE [id] = @serverNodeId AND UPPER([server_role]) = N'SQL')
    THROW 51361, N'SqlServerId 不存在或对应 server_node 不是 SQL 角色', 1;
IF DATABASE_PRINCIPAL_ID(N'monitoring_sql_collector_ingest') IS NULL
    THROW 51362, N'monitoring_sql_collector_ingest 数据库角色不存在', 1;

IF USER_ID(@principal) IS NULL
BEGIN
    DECLARE @createUser nvarchar(max) = N'CREATE USER ' + QUOTENAME(@principal) + N' FOR LOGIN ' + QUOTENAME(@principal);
    EXEC(@createUser);
END;

IF IS_ROLEMEMBER(N'monitoring_sql_collector_ingest', @principal) <> 1
BEGIN
    DECLARE @addRole nvarchar(max) = N'ALTER ROLE [monitoring_sql_collector_ingest] ADD MEMBER ' + QUOTENAME(@principal);
    EXEC(@addRole);
END;

BEGIN TRANSACTION;
UPDATE [dbo].[sql_collector_principal]
SET [principal_name] = @principal, [server_node_id] = @serverNodeId, [enabled] = 1, [updated_at] = SYSUTCDATETIME()
WHERE [collector_id] = @collectorId;

IF @@ROWCOUNT = 0
BEGIN
    IF EXISTS (SELECT 1 FROM [dbo].[sql_collector_principal] WHERE [principal_name] = @principal AND [collector_id] <> @collectorId)
        THROW 51363, N'该 Windows 身份已绑定其他 CollectorId', 1;
    INSERT INTO [dbo].[sql_collector_principal]
        ([principal_name],[collector_id],[server_node_id],[enabled],[created_at])
    VALUES (@principal,@collectorId,@serverNodeId,1,SYSUTCDATETIME());
END;
COMMIT TRANSACTION;

SELECT p.[principal_name], p.[collector_id], p.[server_node_id], p.[enabled],
       CASE WHEN EXISTS (SELECT 1 FROM sys.database_role_members rm
                         JOIN sys.database_principals r ON rm.role_principal_id = r.principal_id
                         JOIN sys.database_principals u ON rm.member_principal_id = u.principal_id
                         WHERE r.name = N'monitoring_sql_collector_ingest' AND u.name = p.[principal_name])
            THEN 1 ELSE 0 END AS [is_ingest_role_member]
FROM [dbo].[sql_collector_principal] p
WHERE p.[collector_id] = @collectorId;
'@

& $sqlcmd -S $MonitoringSqlServer -d $MonitoringDatabase -E -b -I `
    -v "CollectorPrincipal=$WindowsPrincipal" "CollectorId=$CollectorId" "SqlServerId=$SqlServerId" -Q $grantWriteSql
if ($LASTEXITCODE -ne 0) { throw "Failed to grant/bind Monitoring DB ingestion identity for $CollectorId" }

# R1-7: control-plane identity. 1) bind server_node.agent_id to CollectorId; 2) insert agent_token (SHA256 UTF8 hex lowercase, same as AgentAuthService.HashToken).
if (-not [string]::IsNullOrWhiteSpace($AgentTokenPlain)) {
    $tokenHash = [BitConverter]::ToString([Security.Cryptography.SHA256]::Create().ComputeHash([Text.Encoding]::UTF8.GetBytes($AgentTokenPlain))).Replace("-", "").ToLowerInvariant()
    $controlSql = @'
SET NOCOUNT ON;
DECLARE @collectorId nvarchar(100) = N'$(CollectorId)';
DECLARE @serverNodeId bigint = TRY_CONVERT(bigint, N'$(SqlServerId)');
DECLARE @tokenHash nvarchar(64) = N'$(TokenHash)';

UPDATE [dbo].[server_node] SET [agent_id] = @collectorId WHERE [id] = @serverNodeId;

IF NOT EXISTS (SELECT 1 FROM [dbo].[agent_token] WHERE [agent_id] = @collectorId)
    INSERT INTO [dbo].[agent_token] ([agent_id], [server_node_id], [token_hash], [server_role], [enabled], [created_at])
    VALUES (@collectorId, @serverNodeId, @tokenHash, N'SQL', 1, SYSUTCDATETIME());
ELSE
    UPDATE [dbo].[agent_token] SET [token_hash] = @tokenHash, [server_node_id] = @serverNodeId, [enabled] = 1 WHERE [agent_id] = @collectorId;

SELECT [agent_id], [server_node_id], [enabled] FROM [dbo].[agent_token] WHERE [agent_id] = @collectorId;
'@
    & $sqlcmd -S $MonitoringSqlServer -d $MonitoringDatabase -E -b -I `
        -v "CollectorId=$CollectorId" "SqlServerId=$SqlServerId" "TokenHash=$tokenHash" -Q $controlSql
    if ($LASTEXITCODE -ne 0) { throw "Failed to provision control-plane token for $CollectorId" }
    Write-Host "Provisioned control-plane token for $CollectorId (server_node $SqlServerId); store it in SqlCollector appsettings 'SqlCollector:ControlToken'"
}

Write-Host "Configured SqlCollector read role: $WindowsPrincipal -> VIEW SERVER STATE on $SourceSqlServer"
Write-Host "Configured SqlCollector write role: $WindowsPrincipal -> $CollectorId / server_node $SqlServerId on $MonitoringSqlServer\$MonitoringDatabase"
