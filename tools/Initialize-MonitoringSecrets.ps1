<#
.SYNOPSIS
Creates the local secret file and optionally provisions one token for every
registered monitoring node.

.DESCRIPTION
The installer reads C:\SharePointMonitoring\deployment-secrets.json directly.
Environment variables are not required. Existing tokens are preserved unless
-RotateTokens is explicitly supplied.

Run -ProvisionTokens on the Center server after schema 68 is healthy. The DB
connection must be able to write server_node and agent_token.
#>
[CmdletBinding()]
param(
    [string]$EnvironmentPath = 'C:\SharePointMonitoring\environment.json',
    [string]$OutputPath = 'C:\SharePointMonitoring\deployment-secrets.json',
    [string]$ManagementConnectionString,
    [string]$AdminUsername,
    [Security.SecureString]$AdminPassword,
    [long]$EnvironmentId = 0,
    [string]$LogPath = 'C:\ProgramData\SharePointMonitoringFreshProof\initialize-secrets.log',
    [switch]$PrepareCenterCredentials,
    [switch]$ProvisionTokens,
    [switch]$PromptPasswords,
    [switch]$RotateTokens
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'MonitoringRelease.Common.ps1')
New-Item -ItemType Directory -Path (Split-Path -Parent $LogPath) -Force | Out-Null
Set-Content -LiteralPath $LogPath -Value ("# initialize secrets start utc=$([DateTime]::UtcNow.ToString('o'))") -Encoding UTF8
function Log([string]$Message) {
    '{0} {1}' -f ([DateTime]::UtcNow.ToString('o')), $Message |
        Add-Content -LiteralPath $LogPath -Encoding UTF8
}
trap {
    Log ("initialize-secrets-failed=" + ($_ | Out-String))
    exit 1
}

function Resolve-File([string]$Path, [string]$Description) {
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) {
        throw "$Description does not exist: $Path"
    }
    return (Resolve-Path -LiteralPath $Path).ProviderPath
}

function Get-Map($Value) {
    if ($null -eq $Value) { return @{} }
    return ConvertTo-MonitoringMap $Value
}

function Get-ChildMap([hashtable]$Parent, [string]$Name) {
    if (-not $Parent.ContainsKey($Name) -or $null -eq $Parent[$Name]) {
        $Parent[$Name] = @{}
    }
    return Get-Map $Parent[$Name]
}

function Read-SecretText([string]$Prompt) {
    if (-not [Environment]::UserInteractive) {
        throw 'Password prompting requires an interactive PowerShell session'
    }
    $secure = Read-Host $Prompt -AsSecureString
    $bstr = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($secure)
    try { return [Runtime.InteropServices.Marshal]::PtrToStringBSTR($bstr) }
    finally { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($bstr) }
}

function ConvertTo-PlainText {
    param([Parameter(Mandatory)][Security.SecureString]$Value)
    $pointer = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($Value)
    try {
        return [Runtime.InteropServices.Marshal]::PtrToStringBSTR($pointer)
    } finally {
        [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($pointer)
    }
}

function Quote-SqlName([string]$Value) {
    return '[' + $Value.Replace(']', ']]') + ']'
}

function Quote-SqlText([string]$Value) {
    return "N'" + $Value.Replace("'", "''") + "'"
}

function New-SqlLoginName([string]$Prefix, [string]$Identifier) {
    $safe = ($Identifier.ToLowerInvariant() -replace '[^a-z0-9_]', '_').Trim('_')
    if ($safe.Length -gt 36) { $safe = $safe.Substring(0, 36) }
    $sha = [Security.Cryptography.SHA256]::Create()
    try {
        $hash = ([BitConverter]::ToString(
            $sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($Identifier.ToLowerInvariant()))
        )).Replace('-', '').Substring(0, 8).ToLowerInvariant()
    } finally {
        $sha.Dispose()
    }
    return "${Prefix}_${safe}_$hash"
}

function New-SqlPassword {
    $bytes = New-Object byte[] 24
    [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
    return 'SpmA1!' + (($bytes | ForEach-Object { $_.ToString('x2') }) -join '')
}

function New-IntegratedMonitoringConnection($Environment) {
    if (-not $Environment.monitoringSql -or
        [string]::IsNullOrWhiteSpace([string]$Environment.monitoringSql.server) -or
        [string]::IsNullOrWhiteSpace([string]$Environment.monitoringSql.database)) {
        throw 'monitoringSql.server and monitoringSql.database are required'
    }
    $builder = New-Object System.Data.SqlClient.SqlConnectionStringBuilder
    $builder['Data Source'] = [string]$Environment.monitoringSql.server
    $builder['Initial Catalog'] = [string]$Environment.monitoringSql.database
    $builder['Integrated Security'] = $true
    $builder['Encrypt'] = $true
    $builder['TrustServerCertificate'] = ($Environment.monitoringSql.trustServerCertificate -eq $true)
    $builder['Connect Timeout'] = 10
    return $builder.ConnectionString
}

function New-EnvironmentMonitoringConnection($Environment) {
    if (-not $Environment.monitoringSql -or
        [string]::IsNullOrWhiteSpace([string]$Environment.monitoringSql.server) -or
        [string]::IsNullOrWhiteSpace([string]$Environment.monitoringSql.database)) {
        throw 'monitoringSql.server and monitoringSql.database are required'
    }
    $builder = New-Object System.Data.SqlClient.SqlConnectionStringBuilder
    $builder['Data Source'] = [string]$Environment.monitoringSql.server
    $builder['Initial Catalog'] = [string]$Environment.monitoringSql.database
    $builder['Encrypt'] = $true
    $builder['TrustServerCertificate'] = ($Environment.monitoringSql.trustServerCertificate -eq $true)
    $builder['Connect Timeout'] = 15
    if (-not [string]::IsNullOrWhiteSpace([string]$Environment.monitoringSql.username) -and
        -not [string]::IsNullOrWhiteSpace([string]$Environment.monitoringSql.password)) {
        $builder['Integrated Security'] = $false
        $builder['User ID'] = [string]$Environment.monitoringSql.username
        $builder['Password'] = [string]$Environment.monitoringSql.password
        $builder['Persist Security Info'] = $false
    } else {
        $builder['Integrated Security'] = $true
    }
    return $builder.ConnectionString
}

function New-MonitoringLoginConnection(
    [string]$ManagementConnectionString,
    [string]$Login,
    [string]$Password,
    [string]$DataSource,
    [string]$Database
) {
    $builder = New-Object System.Data.SqlClient.SqlConnectionStringBuilder($ManagementConnectionString)
    if ($DataSource) { $builder['Data Source'] = $DataSource }
    if ($Database) { $builder['Initial Catalog'] = $Database }
    $builder['Integrated Security'] = $false
    $builder['User ID'] = $Login
    $builder['Password'] = $Password
    $builder['Persist Security Info'] = $false
    return $builder.ConnectionString
}

function Ensure-MonitoringDatabaseOwner(
    [string]$ManagementConnectionString,
    [string]$Login
) {
    $quotedLogin = Quote-SqlName $Login
    $escapedLogin = Quote-SqlText $Login
    $sql = @"
SET NOCOUNT ON;
IF USER_ID($escapedLogin) IS NULL
    CREATE USER $quotedLogin FOR LOGIN $quotedLogin;
IF IS_ROLEMEMBER(N'db_owner',$escapedLogin)<>1
    ALTER ROLE db_owner ADD MEMBER $quotedLogin;
"@
    Invoke-SqlNonQuery $ManagementConnectionString $sql
}

function Ensure-SecurityAdministrator(
    [string]$ManagementConnectionString,
    [string]$Login
) {
    $master = New-Object System.Data.SqlClient.SqlConnectionStringBuilder($ManagementConnectionString)
    $master['Initial Catalog'] = 'master'
    $quotedLogin = Quote-SqlName $Login
    $escapedLogin = Quote-SqlText $Login
    $sql = @"
IF IS_SRVROLEMEMBER(N'securityadmin',$escapedLogin)<>1
    ALTER SERVER ROLE [securityadmin] ADD MEMBER $quotedLogin;
"@
    Invoke-SqlNonQuery $master.ConnectionString $sql
}

function Ensure-ViewServerState(
    [string]$ManagementConnectionString,
    [string]$Login
) {
    $master = New-Object System.Data.SqlClient.SqlConnectionStringBuilder($ManagementConnectionString)
    $master['Initial Catalog'] = 'master'
    $quotedLogin = Quote-SqlName $Login
    $escapedLogin = Quote-SqlText $Login
    $sql = @"
IF IS_SRVROLEMEMBER(N'sysadmin',$escapedLogin)<>1
   AND NOT EXISTS(SELECT 1 FROM sys.server_permissions
                  WHERE grantee_principal_id=SUSER_ID($escapedLogin)
                    AND permission_name=N'VIEW SERVER STATE')
    GRANT VIEW SERVER STATE TO $quotedLogin;
"@
    Invoke-SqlNonQuery $master.ConnectionString $sql
}

function Invoke-SqlNonQuery([string]$ConnectionString, [string]$Sql) {
    $connection = New-Object System.Data.SqlClient.SqlConnection $ConnectionString
    try {
        $connection.Open()
        $command = $connection.CreateCommand()
        $command.CommandTimeout = 60
        $command.CommandText = $Sql
        $null = $command.ExecuteNonQuery()
        $command.Dispose()
    } finally {
        $connection.Dispose()
    }
}

function Ensure-SqlLogin(
    [string]$ManagementConnectionString,
    [string]$Login,
    [string]$Password
) {
    $master = New-Object System.Data.SqlClient.SqlConnectionStringBuilder($ManagementConnectionString)
    $master['Initial Catalog'] = 'master'
    $quotedLogin = Quote-SqlName $Login
    $escapedLogin = Quote-SqlText $Login
    $escapedPassword = Quote-SqlText $Password
    $sql = @"
IF SUSER_ID($escapedLogin) IS NULL
    CREATE LOGIN $quotedLogin WITH PASSWORD=$escapedPassword, CHECK_POLICY=ON, CHECK_EXPIRATION=OFF;
ELSE
    ALTER LOGIN $quotedLogin WITH PASSWORD=$escapedPassword;
ALTER LOGIN $quotedLogin ENABLE;
"@
    Invoke-SqlNonQuery $master.ConnectionString $sql
}

function Get-ServerNodeId([string]$ManagementConnectionString, [string]$AgentId) {
    $connection = New-Object System.Data.SqlClient.SqlConnection $ManagementConnectionString
    try {
        $connection.Open()
        $command = $connection.CreateCommand()
        $command.CommandText = "SELECT TOP 1 id FROM dbo.server_node WHERE agent_id=$(Quote-SqlText $AgentId)"
        $value = $command.ExecuteScalar()
        if ($null -eq $value -or $value -is [DBNull]) {
            throw "server_node was not found for AgentId '$AgentId'"
        }
        return [long]$value
    } finally {
        $connection.Dispose()
    }
}

function Ensure-AgentSqlBinding(
    [string]$ManagementConnectionString,
    [string]$AgentId,
    [long]$ServerNodeId,
    [string]$Login
) {
    $quotedLogin = Quote-SqlName $Login
    $escapedLogin = Quote-SqlText $Login
    $escapedAgentId = Quote-SqlText $AgentId
    $sql = @"
SET NOCOUNT ON;
SET XACT_ABORT ON;
IF DATABASE_PRINCIPAL_ID(N'monitoring_agent_ingest') IS NULL
    THROW 51262, N'monitoring_agent_ingest role is missing; finish Center schema initialization first', 1;
DECLARE @db_user sysname = (
    SELECT u.name
    FROM sys.database_principals u
    INNER JOIN sys.server_principals l ON l.sid = u.sid
    WHERE l.name = $escapedLogin
);
IF @db_user IS NULL
BEGIN
    CREATE USER $quotedLogin FOR LOGIN $quotedLogin;
    SET @db_user = $escapedLogin;
END;
IF @db_user <> N'dbo'
BEGIN
    IF IS_ROLEMEMBER(N'monitoring_agent_ingest', @db_user) <> 1
        ALTER ROLE [monitoring_agent_ingest] ADD MEMBER $quotedLogin;
END;
BEGIN TRANSACTION;
UPDATE dbo.agent_sql_principal
SET principal_name=$escapedLogin,server_node_id=$ServerNodeId,enabled=1,updated_at=SYSUTCDATETIME()
WHERE agent_id=$escapedAgentId;
IF @@ROWCOUNT=0
BEGIN
    INSERT INTO dbo.agent_sql_principal(principal_name,agent_id,server_node_id,enabled,created_at)
    VALUES($escapedLogin,$escapedAgentId,$ServerNodeId,1,SYSUTCDATETIME());
END;
COMMIT TRANSACTION;
"@
    Invoke-SqlNonQuery $ManagementConnectionString $sql
}

function Ensure-CollectorSqlBinding(
    [string]$ManagementConnectionString,
    [string]$CollectorId,
    [long]$ServerNodeId,
    [string]$Login
) {
    $quotedLogin = Quote-SqlName $Login
    $escapedLogin = Quote-SqlText $Login
    $escapedCollectorId = Quote-SqlText $CollectorId
    $sql = @"
SET NOCOUNT ON;
SET XACT_ABORT ON;
IF DATABASE_PRINCIPAL_ID(N'monitoring_sql_collector_ingest') IS NULL
    THROW 51362, N'monitoring_sql_collector_ingest role is missing; finish Center schema initialization first', 1;
DECLARE @db_user sysname = (
    SELECT u.name
    FROM sys.database_principals u
    INNER JOIN sys.server_principals l ON l.sid = u.sid
    WHERE l.name = $escapedLogin
);
IF @db_user IS NULL
BEGIN
    CREATE USER $quotedLogin FOR LOGIN $quotedLogin;
    SET @db_user = $escapedLogin;
END;
IF @db_user <> N'dbo'
BEGIN
    IF IS_ROLEMEMBER(N'monitoring_sql_collector_ingest', @db_user) <> 1
        ALTER ROLE [monitoring_sql_collector_ingest] ADD MEMBER $quotedLogin;
END;
BEGIN TRANSACTION;
UPDATE dbo.sql_collector_principal
SET principal_name=$escapedLogin,server_node_id=$ServerNodeId,enabled=1,updated_at=SYSUTCDATETIME()
WHERE collector_id=$escapedCollectorId;
IF @@ROWCOUNT=0
BEGIN
    IF EXISTS(SELECT 1 FROM dbo.sql_collector_principal WHERE principal_name=$escapedLogin AND collector_id<>$escapedCollectorId)
        THROW 51363, N'SQL login is already bound to another CollectorId', 1;
    INSERT INTO dbo.sql_collector_principal(principal_name,collector_id,server_node_id,enabled,created_at)
    VALUES($escapedLogin,$escapedCollectorId,$ServerNodeId,1,SYSUTCDATETIME());
END;
COMMIT TRANSACTION;
"@
    Invoke-SqlNonQuery $ManagementConnectionString $sql
}

function Set-TokenFromProvisioner(
    [string]$AgentId,
    [string]$ServerName,
    [string]$ServerRole,
    [string]$ConnectionString,
    [long]$EnvId
) {
    $temporaryRoot = Join-Path ([IO.Path]::GetTempPath()) ('spm-secret-' + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $temporaryRoot -Force | Out-Null
    $tokenFile = Join-Path $temporaryRoot 'token.txt'
    $logFile = Join-Path $temporaryRoot 'provision.log'
    $connectionFile = Join-Path $temporaryRoot 'connection.json'
    try {
        Write-MonitoringPrivateJson -Path $connectionFile -Value @{ connectionString = $ConnectionString }
        $arguments = @(
            '-NoLogo', '-NoProfile', '-ExecutionPolicy', 'Bypass',
            '-File', (Join-Path $PSScriptRoot 'Provision-AgentNode.ps1'),
            '-AgentId', $AgentId,
            '-ServerName', $ServerName,
            '-ServerRole', $ServerRole,
            '-EnvironmentId', [string]$EnvId,
            '-ConnectionStringFile', $connectionFile,
            '-TokenFile', $tokenFile,
            '-LogPath', $logFile
        )
        $powerShellPath = (Get-Process -Id $PID).Path
        if (-not $powerShellPath) { $powerShellPath = Join-Path $PSHOME 'powershell.exe' }
        $previousErrorPreference = $ErrorActionPreference
        try {
            $ErrorActionPreference = 'Continue'
            $output = @(& $powerShellPath @arguments 2>&1)
        } finally {
            $ErrorActionPreference = $previousErrorPreference
        }
        if ($LASTEXITCODE -ne 0) {
            $output | ForEach-Object { Log ("provision-output: " + $_) }
            throw "Token provisioning failed for '$AgentId'. See $logFile"
        }
        if (-not (Test-Path -LiteralPath $tokenFile -PathType Leaf)) {
            throw "Token provisioning did not create a token for '$AgentId'"
        }
        $values = @{}
        foreach ($line in Get-Content -LiteralPath $tokenFile) {
            if ($line -match '^([^=]+)=(.*)$') { $values[$matches[1].Trim()] = $matches[2] }
        }
        if (-not $values.token -or -not $values.serverNodeId) {
            throw "Provisioned token file for '$AgentId' is incomplete"
        }
        $resolvedAgentId = if ($values.agentId) { $values.agentId } else { $AgentId }
        return [pscustomobject]@{
            agentId = $resolvedAgentId
            serverNodeId = [long]$values.serverNodeId
            token = [string]$values.token
        }
    } finally {
        if (Test-Path -LiteralPath $temporaryRoot) {
            Remove-Item -LiteralPath $temporaryRoot -Recurse -Force
        }
    }
}

$environmentFile = Resolve-File $EnvironmentPath 'environment file'
$environment = Get-Content -LiteralPath $environmentFile -Raw | ConvertFrom-Json
Log "environment=$environmentFile provisionTokens=$([bool]$ProvisionTokens)"
$directSqlAccount = (
    -not [string]::IsNullOrWhiteSpace([string]$environment.monitoringSql.username) -and
    -not [string]::IsNullOrWhiteSpace([string]$environment.monitoringSql.password)
)
$sharedRuntimeConnection = if ($directSqlAccount) {
    New-EnvironmentMonitoringConnection $environment
} else {
    $null
}
$secretMap = @{}
if (Test-Path -LiteralPath $OutputPath -PathType Leaf) {
    $secretMap = Get-Map (Get-Content -LiteralPath $OutputPath -Raw | ConvertFrom-Json)
}

foreach ($name in @('serviceAccount', 'connections', 'centerIis', 'agents', 'collectors', 'farms')) {
    $secretMap[$name] = Get-ChildMap $secretMap $name
}

if ($PromptPasswords) {
    $serviceSettings = Get-Map $secretMap['serviceAccount']
    $serviceUser = $null
    if ($environment.serviceAccount) {
        $serviceUser = [string]$environment.serviceAccount.username
    }
    if ($environment.serviceAccount -and $environment.serviceAccount.password) {
        $serviceSettings['password'] = [string]$environment.serviceAccount.password
    }
    $servicePassword = [string]$serviceSettings['password']
    $servicePasswordMissing = $false
    if (-not [string]::IsNullOrWhiteSpace($serviceUser) -and
        $serviceUser -notin @('LocalSystem', 'NT AUTHORITY\SYSTEM')) {
        if ([string]::IsNullOrWhiteSpace($servicePassword)) { $servicePasswordMissing = $true }
    }
    if ($servicePasswordMissing) {
        $serviceSettings['password'] = Read-SecretText "Password for service account $serviceUser"
    }
    if ($environment.centerIis -and $environment.centerIis.appPoolAccount) {
        $centerSettings = Get-ChildMap $secretMap 'centerIis'
        if ([string]::IsNullOrWhiteSpace([string]$centerSettings['appPoolPassword'])) {
            $centerSettings['appPoolPassword'] = Read-SecretText "Password for Center application-pool account $($environment.centerIis.appPoolAccount)"
        }
    }
}

if ($EnvironmentId -le 0) {
    if ($environment.environmentId) {
        $EnvironmentId = [long]$environment.environmentId
    } else {
        $EnvironmentId = 1
    }
}

$environmentChanged = $false
if (($PrepareCenterCredentials -or $ProvisionTokens) -and
    [string]::IsNullOrWhiteSpace($ManagementConnectionString)) {
    if ($directSqlAccount) {
        $ManagementConnectionString = $sharedRuntimeConnection
        Log 'management-connection=environment.json:monitoringSql'
    } elseif (-not [string]::IsNullOrWhiteSpace($AdminUsername)) {
        if (-not $AdminPassword) {
            if (-not [Environment]::UserInteractive) {
                throw 'AdminPassword must be supplied when PowerShell is not interactive'
            }
            $AdminPassword = Read-Host "Password for SQL deployment login $AdminUsername" -AsSecureString
        }
        $password = ConvertTo-PlainText $AdminPassword
        try {
            $builder = New-Object System.Data.SqlClient.SqlConnectionStringBuilder
            $builder['Data Source'] = [string]$environment.monitoringSql.server
            $builder['Initial Catalog'] = [string]$environment.monitoringSql.database
            $builder['Integrated Security'] = $false
            $builder['User ID'] = $AdminUsername
            $builder['Password'] = $password
            $builder['Encrypt'] = $true
            $builder['TrustServerCertificate'] = ($environment.monitoringSql.trustServerCertificate -eq $true)
            $builder['Connect Timeout'] = 15
            $ManagementConnectionString = $builder.ConnectionString
        } finally {
            $password = $null
            if ($builder) { $builder['Password'] = '' }
        }
        Log 'management-connection=sql-login-password'
    } else {
        $deploymentConnection = Resolve-MonitoringSecretValue -SecretsPath $OutputPath `
            -Name 'connections.deployment' -Fallback $null
        if (-not [string]::IsNullOrWhiteSpace($deploymentConnection)) {
            $ManagementConnectionString = $deploymentConnection
            Log 'management-connection=secrets.json:connections.deployment'
        } else {
            $ManagementConnectionString = New-IntegratedMonitoringConnection $environment
            Log 'management-connection=integrated-bootstrap'
        }
    }
}

if ($PrepareCenterCredentials) {
    if ($directSqlAccount) {
        $secretMap['connections']['monitoring'] = $sharedRuntimeConnection
        $secretMap['connections']['deployment'] = $sharedRuntimeConnection
        Log 'center-and-deployment-sql-ready mode=existing-shared-login'
    } else {
    $serviceConnection = [string]$secretMap['connections']['monitoring']
    if ([string]::IsNullOrWhiteSpace($serviceConnection)) {
        $serviceLogin = New-SqlLoginName 'spm_center' ([string]$environment.environmentName)
        $servicePassword = New-SqlPassword
        Ensure-SqlLogin $ManagementConnectionString $serviceLogin $servicePassword
        $serviceConnection = New-MonitoringLoginConnection $ManagementConnectionString $serviceLogin $servicePassword
        Ensure-MonitoringDatabaseOwner $ManagementConnectionString $serviceLogin
        $secretMap['connections']['monitoring'] = $serviceConnection
        Log "center-sql-ready login=$serviceLogin"
    }

    $deploymentConnection = [string]$secretMap['connections']['deployment']
    if ([string]::IsNullOrWhiteSpace($deploymentConnection)) {
        $deploymentLogin = New-SqlLoginName 'spm_deploy' ([string]$environment.environmentName)
        $deploymentPassword = New-SqlPassword
        Ensure-SqlLogin $ManagementConnectionString $deploymentLogin $deploymentPassword
        $deploymentConnection = New-MonitoringLoginConnection $ManagementConnectionString $deploymentLogin $deploymentPassword
        Ensure-MonitoringDatabaseOwner $ManagementConnectionString $deploymentLogin
        Ensure-SecurityAdministrator $ManagementConnectionString $deploymentLogin
        $secretMap['connections']['deployment'] = $deploymentConnection
        Log "deployment-sql-ready login=$deploymentLogin"
    }
    }

    if ($environment.monitoringSql) {
        $environment.monitoringSql | Add-Member -NotePropertyName connectionStringEnv `
            -NotePropertyValue 'connections.monitoring' -Force
        $environment.monitoringSql | Add-Member -NotePropertyName integratedSecurity `
            -NotePropertyValue $false -Force
        $environmentChanged = $true
    }
}
foreach ($node in @($environment.nodes)) {
    $roles = @($node.roles)
    if ($roles -contains 'WfeAgent') {
        $agentId = if ($node.agentId) { [string]$node.agentId } else { [string]$node.name }
        $entry = Get-ChildMap $secretMap['agents'] $agentId
        $mustProvision = $ProvisionTokens -and ($RotateTokens -or [string]::IsNullOrWhiteSpace([string]$entry['token']))
        $serverNodeId = $null
        if ($mustProvision) {
            $role = if ($node.serverRole) { [string]$node.serverRole } else { 'WFE' }
            $result = Set-TokenFromProvisioner $agentId ([string]$node.name) $role $ManagementConnectionString $EnvironmentId
            $entry['token'] = $result.token
            $serverNodeId = [long]$result.serverNodeId
            Log "agent-token-ready id=$agentId serverNodeId=$serverNodeId"
        }
        if ($ProvisionTokens) {
            if ($directSqlAccount) {
                if ($null -eq $serverNodeId) {
                    $serverNodeId = Get-ServerNodeId $ManagementConnectionString $agentId
                }
                $login = [string](New-Object System.Data.SqlClient.SqlConnectionStringBuilder($sharedRuntimeConnection))['User ID']
                Ensure-AgentSqlBinding $ManagementConnectionString $agentId $serverNodeId $login
                $entry['sqlConnectionString'] = $sharedRuntimeConnection
                $secretMap['agents'][$agentId] = $entry
                Log "agent-sql-ready id=$agentId mode=existing-shared-login"
            } else {
                $needsSql = $RotateTokens -or [string]::IsNullOrWhiteSpace([string]$entry['sqlConnectionString'])
                if ($needsSql) {
                    if ($null -eq $serverNodeId) {
                        $serverNodeId = Get-ServerNodeId $ManagementConnectionString $agentId
                    }
                    $login = New-SqlLoginName 'spm_agent' $agentId
                    $password = New-SqlPassword
                    Ensure-SqlLogin $ManagementConnectionString $login $password
                    Ensure-AgentSqlBinding $ManagementConnectionString $agentId $serverNodeId $login
                    $entry['sqlConnectionString'] = New-MonitoringLoginConnection `
                        $ManagementConnectionString $login $password
                    $secretMap['agents'][$agentId] = $entry
                    Log "agent-sql-ready id=$agentId login=$login"
                }
            }
            $node | Add-Member -NotePropertyName agentSqlConnectionSecret `
                -NotePropertyValue "agents.$agentId.sqlConnectionString" -Force
            $environmentChanged = $true
        }
        if (-not [string]::IsNullOrWhiteSpace([string]$entry['token'])) {
            $node | Add-Member -NotePropertyName agentToken -NotePropertyValue ([string]$entry['token']) -Force
            $environmentChanged = $true
        }
    }

    if ($roles -contains 'SqlCollector') {
        if (-not $node.sqlAgentId) { throw "SqlCollector node '$($node.name)' requires sqlAgentId" }
        $collectorId = [string]$node.sqlAgentId
        $entry = Get-ChildMap $secretMap['collectors'] $collectorId
        $mustProvision = $ProvisionTokens -and ($RotateTokens -or [string]::IsNullOrWhiteSpace([string]$entry['token']))
        $serverNodeId = $null
        if ($mustProvision) {
            $serverName = if ($node.monitoredSql -and $node.monitoredSql.server) {
                [string]$node.monitoredSql.server
            } else {
                [string]$node.name
            }
            $result = Set-TokenFromProvisioner $collectorId $serverName 'SQL' $ManagementConnectionString $EnvironmentId
            $entry['token'] = $result.token
            $serverNodeId = [long]$result.serverNodeId
            $node | Add-Member -NotePropertyName sqlServerId -NotePropertyValue $serverNodeId -Force
            $environmentChanged = $true
            Log "collector-token-ready id=$collectorId serverNodeId=$serverNodeId"
        }
        if ($ProvisionTokens) {
            if ($null -eq $serverNodeId) {
                $serverNodeId = Get-ServerNodeId $ManagementConnectionString $collectorId
                $node | Add-Member -NotePropertyName sqlServerId -NotePropertyValue $serverNodeId -Force
                $environmentChanged = $true
            }
            if ($directSqlAccount) {
                $login = [string](New-Object System.Data.SqlClient.SqlConnectionStringBuilder($sharedRuntimeConnection))['User ID']
                Ensure-CollectorSqlBinding $ManagementConnectionString $collectorId $serverNodeId $login
                $entry['monitoringConnectionString'] = $sharedRuntimeConnection
                $secretMap['collectors'][$collectorId] = $entry
                Log "collector-sql-ready id=$collectorId mode=existing-shared-login"
            } else {
            $needsSql = $RotateTokens -or [string]::IsNullOrWhiteSpace([string]$entry['monitoringConnectionString'])
            if ($needsSql) {
                $login = New-SqlLoginName 'spm_sql' $collectorId
                $password = New-SqlPassword
                Ensure-SqlLogin $ManagementConnectionString $login $password
                Ensure-CollectorSqlBinding $ManagementConnectionString $collectorId $serverNodeId $login
                $entry['monitoringConnectionString'] = New-MonitoringLoginConnection `
                    $ManagementConnectionString $login $password
                $secretMap['collectors'][$collectorId] = $entry
                Log "collector-sql-ready id=$collectorId login=$login"
            }
            }
            $sourceServer = if ($node.monitoredSql -and $node.monitoredSql.server) {
                [string]$node.monitoredSql.server
            } else {
                throw "SqlCollector '$collectorId' requires monitoredSql.server"
            }
            $sourceDatabase = if ($node.monitoredSql.database) {
                [string]$node.monitoredSql.database
            } else {
                'master'
            }
            $sourceNeedsCredential = $RotateTokens -or
                [string]::IsNullOrWhiteSpace([string]$entry['sourceConnectionString'])
            if ($directSqlAccount) {
                $sourceBuilder = New-Object System.Data.SqlClient.SqlConnectionStringBuilder($sharedRuntimeConnection)
                $sourceBuilder['Data Source'] = $sourceServer
                $sourceBuilder['Initial Catalog'] = $sourceDatabase
                $entry['sourceConnectionString'] = $sourceBuilder.ConnectionString
                $secretMap['collectors'][$collectorId] = $entry
                Log "collector-source-sql-ready id=$collectorId mode=existing-shared-login"
            } elseif ($sourceNeedsCredential) {
                $sourceAdminSecret = "collectors.$collectorId.sourceAdminConnectionString"
                $sourceAdminConnection = Resolve-MonitoringSecretValue -SecretsPath $OutputPath `
                    -Name $sourceAdminSecret -Fallback $null
                if ([string]::IsNullOrWhiteSpace($sourceAdminConnection)) {
                    $managementBuilder = New-Object System.Data.SqlClient.SqlConnectionStringBuilder($ManagementConnectionString)
                    if ([string]$managementBuilder['Data Source'] -ine $sourceServer) {
                        throw "Source SQL '$sourceServer' differs from Monitoring SQL '$($managementBuilder['Data Source'])'; provide '$sourceAdminSecret' in deployment-secrets.json"
                    }
                    $sourceAdminConnection = $ManagementConnectionString
                }
                $sourceLogin = New-SqlLoginName 'spm_source' $collectorId
                $sourcePassword = New-SqlPassword
                Ensure-SqlLogin $sourceAdminConnection $sourceLogin $sourcePassword
                Ensure-ViewServerState $sourceAdminConnection $sourceLogin
                $entry['sourceConnectionString'] = New-MonitoringLoginConnection `
                    $sourceAdminConnection $sourceLogin $sourcePassword $sourceServer $sourceDatabase
                $secretMap['collectors'][$collectorId] = $entry
                Log "collector-source-sql-ready id=$collectorId login=$sourceLogin"
            }
            if (-not $directSqlAccount) {
                $node.monitoredSql | Add-Member -NotePropertyName connectionStringSecret `
                    -NotePropertyValue "collectors.$collectorId.sourceConnectionString" -Force
            }
            $node.monitoredSql | Add-Member -NotePropertyName integratedSecurity `
                -NotePropertyValue $false -Force
            $node | Add-Member -NotePropertyName collectorSqlConnectionSecret `
                -NotePropertyValue "collectors.$collectorId.monitoringConnectionString" -Force
            $environmentChanged = $true
        }
        if (-not [string]::IsNullOrWhiteSpace([string]$entry['token'])) {
            $node | Add-Member -NotePropertyName sqlToken -NotePropertyValue ([string]$entry['token']) -Force
            $environmentChanged = $true
        }
    }

    if ($roles -contains 'FarmInventory') {
        if (-not $node.farmAgentId) { throw "FarmInventory node '$($node.name)' requires farmAgentId" }
        $collectorId = [string]$node.farmAgentId
        $entry = Get-ChildMap $secretMap['farms'] $collectorId
        $mustProvision = $ProvisionTokens -and ($RotateTokens -or [string]::IsNullOrWhiteSpace([string]$entry['token']))
        if ($mustProvision) {
            $result = Set-TokenFromProvisioner $collectorId ([string]$node.name) 'ARCHIVE' $ManagementConnectionString $EnvironmentId
            $entry['token'] = $result.token
            $secretMap['farms'][$collectorId] = $entry
            Log "farm-token-ready id=$collectorId serverNodeId=$($result.serverNodeId)"
        }
        if (-not [string]::IsNullOrWhiteSpace([string]$entry['token'])) {
            $node | Add-Member -NotePropertyName farmToken -NotePropertyValue ([string]$entry['token']) -Force
            $environmentChanged = $true
        }
    }
}

Write-MonitoringPrivateJson -Path $OutputPath -Value $secretMap
if ($environmentChanged) {
    Write-MonitoringPrivateJson -Path $environmentFile -Value $environment
}

$summary = [ordered]@{
    status = 'PASS'
    environment = $environmentFile
    secrets = (Resolve-Path -LiteralPath $OutputPath).ProviderPath
    provisioned = [bool]$ProvisionTokens
    agentTokens = @($secretMap['agents'].Keys | Where-Object {
        -not [string]::IsNullOrWhiteSpace([string]$secretMap['agents'][$_]['token'])
    }).Count
    sqlCollectorTokens = @($secretMap['collectors'].Keys | Where-Object {
        -not [string]::IsNullOrWhiteSpace([string]$secretMap['collectors'][$_]['token'])
    }).Count
    farmTokens = @($secretMap['farms'].Keys | Where-Object {
        -not [string]::IsNullOrWhiteSpace([string]$secretMap['farms'][$_]['token'])
    }).Count
    agentSqlConnections = @($secretMap['agents'].Keys | Where-Object {
        -not [string]::IsNullOrWhiteSpace([string]$secretMap['agents'][$_]['sqlConnectionString'])
    }).Count
    sqlCollectorConnections = @($secretMap['collectors'].Keys | Where-Object {
        -not [string]::IsNullOrWhiteSpace([string]$secretMap['collectors'][$_]['monitoringConnectionString'])
    }).Count
    sqlCollectorSourceConnections = @($secretMap['collectors'].Keys | Where-Object {
        -not [string]::IsNullOrWhiteSpace([string]$secretMap['collectors'][$_]['sourceConnectionString'])
    }).Count
}
$summary | ConvertTo-Json -Depth 4
Log ("initialize-secrets-summary agentTokens={0} sqlCollectorTokens={1} farmTokens={2} agentSqlConnections={3} sqlCollectorConnections={4} sqlCollectorSourceConnections={5}" -f
    $summary.agentTokens,$summary.sqlCollectorTokens,$summary.farmTokens,$summary.agentSqlConnections,
    $summary.sqlCollectorConnections,$summary.sqlCollectorSourceConnections)
Log 'initialize-secrets-done'
exit 0
