[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ReleaseDir,
    [Parameter(Mandatory)][string]$RuntimeInstallerPath,
    [string]$MachineName = 'EXAMPLE',
    [string]$CenterBaseUrl = '',
    [string]$OutputParent,
    [string]$DocRoot
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'MonitoringRelease.Common.ps1')
$repo = Split-Path -Parent $PSScriptRoot
if (-not $OutputParent) { $OutputParent = Join-Path $repo 'release' }
if (-not $DocRoot) { $DocRoot = Join-Path $repo 'docs' }
if ($MachineName -notmatch '^[A-Za-z0-9][A-Za-z0-9._-]{0,99}$') {
    throw "Invalid machine name: $MachineName"
}
if (-not $CenterBaseUrl) { $CenterBaseUrl = "http://$MachineName`:5000" }
if ($CenterBaseUrl -notmatch '^https?://[A-Za-z0-9.:\-\[\]]+(/[^''\s]*)?$') {
    throw "Invalid CenterBaseUrl: $CenterBaseUrl"
}

$releasePath = (Resolve-Path -LiteralPath $ReleaseDir).ProviderPath
$release = Get-Content -LiteralPath (Join-Path $releasePath 'release.json') -Raw | ConvertFrom-Json
$version = [string]$release.version
$packageName = "SharePointMonitoring-Manual-$MachineName-$version"
$stage = Resolve-MonitoringChildPath $OutputParent $packageName
$archivePath = Join-Path $OutputParent ($packageName + '.zip')
if (Test-Path -LiteralPath $stage) { throw "Manual package directory already exists: $stage" }
if (Test-Path -LiteralPath $archivePath) { throw "Manual package archive already exists: $archivePath" }

function New-HexSecret {
    $bytes = New-Object byte[] 32
    [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
    return -join ($bytes | ForEach-Object { $_.ToString('x2') })
}
function Get-HexSha256([string]$Value) {
    $sha = [Security.Cryptography.SHA256]::Create()
    try {
        return -join ($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($Value)) |
            ForEach-Object { $_.ToString('x2') })
    } finally {
        $sha.Dispose()
    }
}
function Save-JsonFile([string]$Path, $Value) {
    [IO.File]::WriteAllText($Path, ($Value | ConvertTo-Json -Depth 40),
        (New-Object Text.UTF8Encoding($false)))
}

$wfeAgentId = $MachineName
$sqlCollectorId = "SQLCOLLECTOR-$MachineName"
$farmAgentId = "ACCESS-$MachineName"
$wfeToken = New-HexSecret
$sqlToken = New-HexSecret
$farmToken = New-HexSecret

New-Item -ItemType Directory -Path $stage -Force | Out-Null
foreach ($role in @('Center','Worker','WfeAgent','SqlCollector','FarmInventory')) {
    $sourceRole = Join-Path $releasePath $role
    if (-not (Test-Path -LiteralPath $sourceRole -PathType Container)) {
        throw "Role directory is missing: $sourceRole"
    }
    Copy-Item -LiteralPath $sourceRole -Destination $stage -Recurse
    $manifest = Join-Path $stage "$role\manifest.json"
    if (Test-Path -LiteralPath $manifest) { Remove-Item -LiteralPath $manifest -Force }
}

$centerConfigPath = Join-Path $stage 'Center\appsettings.json'
$centerConfig = Get-Content -LiteralPath $centerConfigPath -Raw | ConvertFrom-Json
$centerConfig.Monitoring.ConnectionString = '<SQL_CONNECTION_STRING>'
$centerConfig.Monitoring.DisableNegotiateAuth = $true
$centerConfig.Monitoring.ProcessActivity.OperatorGroups = @('SystemAdmin')
$centerConfig.Archive.OpenUrlBase = "$CenterBaseUrl/api/archive/open"
$centerConfig.DocPreview.PublicBaseUrl = $CenterBaseUrl
Save-JsonFile $centerConfigPath $centerConfig

$workerConfigPath = Join-Path $stage 'Worker\appsettings.json'
$workerConfig = Get-Content -LiteralPath $workerConfigPath -Raw | ConvertFrom-Json
$workerConfig.Monitoring.ConnectionString = '<SQL_CONNECTION_STRING>'
$workerConfig.Monitoring.Notification.PlatformUrl = $CenterBaseUrl
Save-JsonFile $workerConfigPath $workerConfig

$agentConfigPath = Join-Path $stage 'WfeAgent\appsettings.json'
$agentConfig = Get-Content -LiteralPath $agentConfigPath -Raw | ConvertFrom-Json
$agentConfig.Agent.SqlConnectionString = '<SQL_CONNECTION_STRING>'
$agentConfig.Agent.AgentId = $wfeAgentId
$agentConfig.Agent.ServerName = $MachineName
$agentConfig.Agent.CenterBaseUrl = $CenterBaseUrl
$agentConfig.Agent.Token = $wfeToken
Save-JsonFile $agentConfigPath $agentConfig

$sqlConfigPath = Join-Path $stage 'SqlCollector\appsettings.json'
$sqlConfig = Get-Content -LiteralPath $sqlConfigPath -Raw | ConvertFrom-Json
$sqlConfig.SqlCollector.ConnectionString = '<SQL_CONNECTION_STRING>'
$sqlConfig.SqlCollector.MonitoringConnectionString = '<SQL_CONNECTION_STRING>'
$sqlConfig.SqlCollector.CollectorId = $sqlCollectorId
$sqlConfig.SqlCollector.ControlToken = $sqlToken
$sqlConfig.SqlCollector.CenterBaseUrl = $CenterBaseUrl
$sqlConfig.SqlCollector.SqlServerId = 0
Save-JsonFile $sqlConfigPath $sqlConfig

$farmConfigPath = Join-Path $stage 'FarmInventory\accesscollector.config.json'
$farmConfig = Get-Content -LiteralPath $farmConfigPath -Raw | ConvertFrom-Json
$farmConfig.CollectorId = $farmAgentId
$farmConfig.CenterBaseUrl = $CenterBaseUrl
$farmConfig.Token = $farmToken
Save-JsonFile $farmConfigPath $farmConfig

$wfeHash = Get-HexSha256 $wfeToken
$sqlHash = Get-HexSha256 $sqlToken
$farmHash = Get-HexSha256 $farmToken
$sqlScript = @"
SET NOCOUNT ON;
SET XACT_ABORT ON;

-- This package is generated for one machine running multiple monitoring roles.
DECLARE @MachineName nvarchar(100) = N'$MachineName';
DECLARE @CenterBaseUrl nvarchar(500) = N'$CenterBaseUrl';
DECLARE @WfeAgentId nvarchar(100) = N'$wfeAgentId';
DECLARE @SqlCollectorId nvarchar(100) = N'$sqlCollectorId';
DECLARE @FarmAgentId nvarchar(100) = N'$farmAgentId';
DECLARE @WfeTokenHash varchar(64) = '$wfeHash';
DECLARE @SqlTokenHash varchar(64) = '$sqlHash';
DECLARE @FarmTokenHash varchar(64) = '$farmHash';
DECLARE @EnvironmentId bigint =
    COALESCE((SELECT TOP (1) id FROM dbo.environment WHERE is_active = 1 ORDER BY id),
             (SELECT TOP (1) id FROM dbo.environment ORDER BY id));
DECLARE @WfeNodeId bigint;
DECLARE @SqlNodeId bigint;
DECLARE @FarmNodeId bigint;

IF @EnvironmentId IS NULL
    THROW 52001, N'No environment row exists. Initialize the monitoring schema first.', 1;

BEGIN TRANSACTION;

SELECT @WfeNodeId = id FROM dbo.server_node WHERE agent_id = @WfeAgentId;
IF @WfeNodeId IS NULL
BEGIN
    INSERT INTO dbo.server_node
        (environment_id, server_name, server_role, agent_id, machine_name, agent_role,
         status, desired_config_version)
    VALUES
        (@EnvironmentId, @MachineName, N'WFE', @WfeAgentId, @MachineName, N'MONITORING',
         N'Unknown', 0);
    SET @WfeNodeId = SCOPE_IDENTITY();
END
ELSE
    UPDATE dbo.server_node
       SET environment_id=@EnvironmentId, server_name=@MachineName, server_role=N'WFE',
           machine_name=@MachineName, agent_role=N'MONITORING', status=N'Unknown'
     WHERE id=@WfeNodeId;

SELECT @SqlNodeId = id FROM dbo.server_node WHERE agent_id = @SqlCollectorId;
IF @SqlNodeId IS NULL
BEGIN
    INSERT INTO dbo.server_node
        (environment_id, server_name, server_role, agent_id, machine_name, agent_role,
         status, desired_config_version)
    VALUES
        (@EnvironmentId, @MachineName, N'SQL', @SqlCollectorId, @MachineName, N'MONITORING',
         N'Unknown', 0);
    SET @SqlNodeId = SCOPE_IDENTITY();
END
ELSE
    UPDATE dbo.server_node
       SET environment_id=@EnvironmentId, server_name=@MachineName, server_role=N'SQL',
           machine_name=@MachineName, agent_role=N'MONITORING', status=N'Unknown'
     WHERE id=@SqlNodeId;

SELECT @FarmNodeId = id FROM dbo.server_node WHERE agent_id = @FarmAgentId;
IF @FarmNodeId IS NULL
BEGIN
    INSERT INTO dbo.server_node
        (environment_id, server_name, server_role, agent_id, machine_name, agent_role,
         status, desired_config_version)
    VALUES
        (@EnvironmentId, @MachineName, N'ARCHIVE', @FarmAgentId, @MachineName, N'ARCHIVE',
         N'Unknown', 0);
    SET @FarmNodeId = SCOPE_IDENTITY();
END
ELSE
    UPDATE dbo.server_node
       SET environment_id=@EnvironmentId, server_name=@MachineName, server_role=N'ARCHIVE',
           machine_name=@MachineName, agent_role=N'ARCHIVE', status=N'Unknown'
     WHERE id=@FarmNodeId;

IF EXISTS (SELECT 1 FROM dbo.agent_token WHERE agent_id=@WfeAgentId)
    UPDATE dbo.agent_token SET token_hash=@WfeTokenHash, server_node_id=@WfeNodeId,
        server_role=N'WFE', enabled=1, expires_at=NULL, created_at=SYSUTCDATETIME()
    WHERE agent_id=@WfeAgentId;
ELSE
    INSERT INTO dbo.agent_token
        (agent_id, server_node_id, token_hash, server_role, enabled, created_at)
    VALUES
        (@WfeAgentId, @WfeNodeId, @WfeTokenHash, N'WFE', 1, SYSUTCDATETIME());

IF EXISTS (SELECT 1 FROM dbo.agent_token WHERE agent_id=@SqlCollectorId)
    UPDATE dbo.agent_token SET token_hash=@SqlTokenHash, server_node_id=@SqlNodeId,
        server_role=N'SQL', enabled=1, expires_at=NULL, created_at=SYSUTCDATETIME()
    WHERE agent_id=@SqlCollectorId;
ELSE
    INSERT INTO dbo.agent_token
        (agent_id, server_node_id, token_hash, server_role, enabled, created_at)
    VALUES
        (@SqlCollectorId, @SqlNodeId, @SqlTokenHash, N'SQL', 1, SYSUTCDATETIME());

IF EXISTS (SELECT 1 FROM dbo.agent_token WHERE agent_id=@FarmAgentId)
    UPDATE dbo.agent_token SET token_hash=@FarmTokenHash, server_node_id=@FarmNodeId,
        server_role=N'ARCHIVE', enabled=1, expires_at=NULL, created_at=SYSUTCDATETIME()
    WHERE agent_id=@FarmAgentId;
ELSE
    INSERT INTO dbo.agent_token
        (agent_id, server_node_id, token_hash, server_role, enabled, created_at)
    VALUES
        (@FarmAgentId, @FarmNodeId, @FarmTokenHash, N'ARCHIVE', 1, SYSUTCDATETIME());

IF EXISTS (SELECT 1 FROM dbo.agent_sql_principal WHERE agent_id=@WfeAgentId)
    UPDATE dbo.agent_sql_principal
       SET principal_name=ORIGINAL_LOGIN(), server_node_id=@WfeNodeId,
           enabled=1, updated_at=SYSUTCDATETIME()
     WHERE agent_id=@WfeAgentId;
ELSE
    INSERT INTO dbo.agent_sql_principal
        (principal_name, agent_id, server_node_id, enabled, created_at)
    VALUES
        (ORIGINAL_LOGIN(), @WfeAgentId, @WfeNodeId, 1, SYSUTCDATETIME());

IF EXISTS (SELECT 1 FROM dbo.sql_collector_principal WHERE collector_id=@SqlCollectorId)
    UPDATE dbo.sql_collector_principal
       SET principal_name=ORIGINAL_LOGIN(), server_node_id=@SqlNodeId,
           enabled=1, updated_at=SYSUTCDATETIME()
     WHERE collector_id=@SqlCollectorId;
ELSE
    INSERT INTO dbo.sql_collector_principal
        (principal_name, collector_id, server_node_id, enabled, created_at)
    VALUES
        (ORIGINAL_LOGIN(), @SqlCollectorId, @SqlNodeId, 1, SYSUTCDATETIME());

COMMIT TRANSACTION;

SELECT role_name, agent_id, server_node_id
FROM (
    SELECT N'WfeAgent' AS role_name, @WfeAgentId AS agent_id, @WfeNodeId AS server_node_id
    UNION ALL
    SELECT N'SqlCollector', @SqlCollectorId, @SqlNodeId
    UNION ALL
    SELECT N'FarmInventory', @FarmAgentId, @FarmNodeId
) x
ORDER BY role_name;
"@
[IO.File]::WriteAllText((Join-Path $stage '00-Register-Secrets.sql'), $sqlScript,
    (New-Object Text.UTF8Encoding($true)))

$runtimeName = Split-Path -Leaf $RuntimeInstallerPath
Copy-Item -LiteralPath $RuntimeInstallerPath -Destination (Join-Path $stage $runtimeName)
Copy-Item -LiteralPath (Join-Path $DocRoot '手工部署-无Windows登录-2026.10.22.md') `
    -Destination (Join-Path $stage 'README-手工部署.md')
[pscustomobject]@{
    packageName = $packageName
    applicationVersion = $version
    machineName = $MachineName
    centerBaseUrl = $CenterBaseUrl
    wfeAgentId = $wfeAgentId
    sqlCollectorId = $sqlCollectorId
    farmAgentId = $farmAgentId
} | ConvertTo-Json -Depth 5 |
    Set-Content -LiteralPath (Join-Path $stage 'package.json') -Encoding UTF8

$archive = New-MonitoringReleaseArchive -ReleaseDir $stage -ArchivePath $archivePath
[pscustomobject]@{
    status = 'PASS'
    packageDirectory = $stage
    archive = $archive.path
    archiveSha256 = $archive.sha256
    bytes = $archive.bytes
    applicationVersion = $version
    machineName = $MachineName
} | ConvertTo-Json
exit 0
