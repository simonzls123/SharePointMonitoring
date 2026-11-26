<#
.SYNOPSIS
    Grants one Monitoring.Agent Windows identity the least privileges required for TVP stored-procedure ingestion.
.DESCRIPTION
    Run after sql/26_agent_direct_sql_ingest.sql. The script creates a Windows login/user when missing,
    adds it only to monitoring_agent_ingest, and binds ORIGINAL_LOGIN() to the existing server_node AgentId.
    It does not grant db_datawriter, table DML, db_owner, or SharePoint content database permissions.
.EXAMPLE
    .\Grant-AgentSqlIngest.ps1 -SqlServer sqlmon.contoso.local -AgentId WFE01-Agent -WindowsPrincipal 'CONTOSO\WFE01$'
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$SqlServer,
    [ValidatePattern('^[A-Za-z0-9_]+$')][string]$Database = 'SharePointMonitoring',
    [Parameter(Mandatory = $true)][ValidatePattern('^[A-Za-z0-9._-]{1,100}$')][string]$AgentId,
    [Parameter(Mandatory = $true)][ValidatePattern('^[A-Za-z0-9._-]+\\[A-Za-z0-9._$-]+$')][string]$WindowsPrincipal
)

$ErrorActionPreference = 'Stop'
$sqlcmd = (Get-Command sqlcmd.exe -ErrorAction Stop).Source

$masterSql = @'
SET NOCOUNT ON;
DECLARE @principal sysname = N'$(AgentPrincipal)';
IF NOT EXISTS (SELECT 1 FROM sys.server_principals WHERE [name] = @principal)
BEGIN
    DECLARE @createLogin nvarchar(max) = N'CREATE LOGIN ' + QUOTENAME(@principal) + N' FROM WINDOWS';
    EXEC(@createLogin);
END;
'@

& $sqlcmd -S $SqlServer -d master -E -b -I -v "AgentPrincipal=$WindowsPrincipal" -Q $masterSql
if ($LASTEXITCODE -ne 0) { throw "Failed to create/verify Windows login $WindowsPrincipal" }

$databaseSql = @'
SET NOCOUNT ON;
SET XACT_ABORT ON;
DECLARE @principal sysname = N'$(AgentPrincipal)';
DECLARE @agentId nvarchar(100) = N'$(AgentId)';
DECLARE @serverNodeId bigint = (SELECT [id] FROM [dbo].[server_node] WHERE [agent_id] = @agentId);

IF OBJECT_ID(N'[ingest].[usp_ingest_monitoring_batch_v1]', N'P') IS NULL
    THROW 51260, N'请先应用 sql/26_agent_direct_sql_ingest.sql', 1;
IF @serverNodeId IS NULL
    THROW 51261, N'找不到对应 AgentId 的 server_node，请先完成中心节点与心跳身份配置', 1;
IF DATABASE_PRINCIPAL_ID(N'monitoring_agent_ingest') IS NULL
    THROW 51262, N'monitoring_agent_ingest 数据库角色不存在', 1;

IF USER_ID(@principal) IS NULL
BEGIN
    DECLARE @createUser nvarchar(max) = N'CREATE USER ' + QUOTENAME(@principal) + N' FOR LOGIN ' + QUOTENAME(@principal);
    EXEC(@createUser);
END;

IF IS_ROLEMEMBER(N'monitoring_agent_ingest', @principal) <> 1
BEGIN
    DECLARE @addRole nvarchar(max) = N'ALTER ROLE [monitoring_agent_ingest] ADD MEMBER ' + QUOTENAME(@principal);
    EXEC(@addRole);
END;

BEGIN TRANSACTION;
UPDATE [dbo].[agent_sql_principal]
SET [principal_name] = @principal, [server_node_id] = @serverNodeId, [enabled] = 1, [updated_at] = SYSUTCDATETIME()
WHERE [agent_id] = @agentId;

IF @@ROWCOUNT = 0
BEGIN
    IF EXISTS (SELECT 1 FROM [dbo].[agent_sql_principal] WHERE [principal_name] = @principal AND [agent_id] <> @agentId)
        THROW 51263, N'该 Windows 身份已绑定其他 AgentId', 1;
    INSERT INTO [dbo].[agent_sql_principal]
        ([principal_name],[agent_id],[server_node_id],[enabled],[created_at])
    VALUES (@principal,@agentId,@serverNodeId,1,SYSUTCDATETIME());
END;
COMMIT TRANSACTION;

SELECT p.[principal_name], p.[agent_id], p.[server_node_id], p.[enabled],
       IS_ROLEMEMBER(N'monitoring_agent_ingest', p.[principal_name]) AS [is_ingest_role_member]
FROM [dbo].[agent_sql_principal] p
WHERE p.[agent_id] = @agentId;
'@

& $sqlcmd -S $SqlServer -d $Database -E -b -I `
    -v "AgentPrincipal=$WindowsPrincipal" "AgentId=$AgentId" -Q $databaseSql
if ($LASTEXITCODE -ne 0) { throw "Failed to grant/bind SQL ingestion identity for $AgentId" }

Write-Host "Granted stored-procedure-only Monitoring ingestion: $WindowsPrincipal -> $AgentId"
