<#
.SYNOPSIS
Generate one role's configuration from one environment file. Existing configuration can be used as a baseline.
.DESCRIPTION
The one-account environment can carry its SQL username/password directly.
Generated tokens may still be read from the restricted local secret file.
Output ACL is restricted and credential values are never printed.
Upgrade callers should preserve all appsettings overlays separately and use this tool only for intended overrides.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$TopologyPath,
    [Parameter(Mandatory)][ValidateSet('Center','Worker','WfeAgent','SqlCollector','FarmInventory')][string]$Role,
    [string]$NodeName=$env:COMPUTERNAME,
    [Parameter(Mandatory)][string]$OutputPath,
    [string]$BaseConfigPath,
    [string]$SecretsPath='C:\SharePointMonitoring\deployment-secrets.json',
    [switch]$Force
)
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot 'MonitoringRelease.Common.ps1')
if ((Test-Path -LiteralPath $OutputPath) -and -not $Force) { throw 'Output already exists; use a new path or explicitly select Force' }
$top=ConvertTo-MonitoringMap (Get-Content -LiteralPath $TopologyPath -Raw | ConvertFrom-Json)
$nodes=@($top.nodes | Where-Object { $_.name -ieq $NodeName })
if ($nodes.Count -ne 1 -or @($nodes[0].roles) -notcontains $Role) { throw 'Node/role must match exactly one environment entry' }
$node=$nodes[0]
$config=if ($BaseConfigPath) { ConvertTo-MonitoringMap (Get-Content -LiteralPath $BaseConfigPath -Raw | ConvertFrom-Json) } else { @{} }
$center=[uri]$top.centerBaseUrl
if (-not $center.IsAbsoluteUri -or $center.Scheme -notin @('http','https')) { throw 'centerBaseUrl must be an absolute HTTP(S) URL' }
function Secret([string]$Name,[string]$Fallback) {
    if (-not $Name) { return $Fallback }
    $required = [string]::IsNullOrWhiteSpace($Fallback)
    return Resolve-MonitoringSecretValue -SecretsPath $SecretsPath -Name $Name `
        -Fallback $Fallback -Required:$required
}
function SqlConnection($settings,[string]$fallback) {
    if ($settings.server -and $settings.database -and $settings.username -and $settings.password) {
        $b=New-Object System.Data.SqlClient.SqlConnectionStringBuilder
        $b['Data Source']=[string]$settings.server
        $b['Initial Catalog']=[string]$settings.database
        $b['Integrated Security']=$false
        $b['User ID']=[string]$settings.username
        $b['Password']=[string]$settings.password
        $b['Encrypt']=$true
        $b['TrustServerCertificate']=($settings.trustServerCertificate -eq $true)
        $b['Connect Timeout']=15
        return $b.ConnectionString
    }
    if ($fallback) { return $fallback }
    $secretName = if ($settings.connectionStringEnv) { $settings.connectionStringEnv }
        elseif ($settings.connectionStringSecret) { $settings.connectionStringSecret }
        else { $null }
    if ($secretName) { return Secret $secretName $null }
    if (-not $settings.server -or -not $settings.database) { throw 'SQL server and database are required' }
    $b=New-Object System.Data.SqlClient.SqlConnectionStringBuilder
    $b['Data Source']=$settings.server; $b['Initial Catalog']=$settings.database
    $b['Integrated Security']=$true; $b['Encrypt']=$true; $b['TrustServerCertificate']=($settings.trustServerCertificate -eq $true)
    return $b.ConnectionString
}
function Modules($names,[string]$kind,$baseline) {
    $map=@{}
    if ($baseline) {
        foreach ($key in $baseline.Keys) {
            $map[$key]=ConvertTo-MonitoringMap $baseline[$key]
            $map[$key].Enabled=$false
        }
    }
    $aliases=@{ PerfCounter='Performance'; EventLog='WindowsEventLog'; Uls='UlsErrors'; ServiceStatus='WindowsServices'; AppPool='IisAppPools'; Waits='WaitStats'; FileIo='FileIo'; Diagnostics='TopSql' }
    $allowed=if ($kind -eq 'WfeAgent') { @('IisTraffic','UlsErrors','WindowsEventLog','Performance','IisAppPools','WindowsServices','ProcessMonitoring','ProcessActivity') }
        else { @('Connections','ActiveRequests','WaitStats','FileIO','SqlPerformance','TempDb','Deadlocks','DatabaseCapacity','BackupHistory','TopSql','QueryPlan','IndexHealth','AvailabilityGroup') }
    foreach ($name in @($names)) {
        $key=if ($aliases.ContainsKey($name)) { $aliases[$name] } else { $name }
        if ($allowed -notcontains $key) { throw "Unknown $kind module: $name" }
        if (-not $map.ContainsKey($key)) { $map[$key]=@{AllowRemoteOverride=$true} }
        $map[$key].Enabled=$true
    }
    return $map
}
if (-not $config.Logging) { $config.Logging=@{LogLevel=@{Default='Information';'Microsoft.AspNetCore'='Warning'}} }
switch ($Role) {
    {$_ -in @('Center','Worker')} {
        if (-not $config.Monitoring) { $config.Monitoring=@{} }
        $config.Monitoring.ConnectionString=SqlConnection $top.monitoringSql $config.Monitoring.ConnectionString
        $config.Monitoring.Provider='sqlserver'; $config.Monitoring.SeedDemo=$false
        $config.Monitoring.AgentSideAggregation=$true
        if ($Role -eq 'Center') {
            # Existing installations may have manually applied migrations with incomplete history.
            # Never turn automatic replay on as a side effect of an upgrade.
            if (-not $BaseConfigPath) { $config.Monitoring.AutoMigrate=$true }
            $config.Monitoring.DisableNegotiateAuth=$true
            $diagnostics=if ($top.diagnostics) { $top.diagnostics } else { @{} }
            $config.Monitoring.ProcessActivity=@{
                Operators=@($diagnostics.operators)
                OperatorGroups=@($diagnostics.operatorGroups)
            }
        }
    }
    'WfeAgent' {
        if (-not $config.Agent) { $config.Agent=@{} }
        $a=$config.Agent
        if (-not $node.agentId) { throw 'agentId is required' }
        $a.AgentId=$node.agentId; $a.ServerName=$node.name; $a.CenterBaseUrl=$top.centerBaseUrl
        $a.ServerRole=if ($node.serverRole) { $node.serverRole } else { 'WFE' }
        $tokenSecret = if ($node.agentTokenEnv) { $node.agentTokenEnv }
            elseif ($node.agentTokenSecret) { $node.agentTokenSecret }
            else { "agents.$($node.agentId).token" }
        $existingAgentToken=[string]$a.Token
        $a.Token=if ($BaseConfigPath -and -not [string]::IsNullOrWhiteSpace($existingAgentToken) -and
            $existingAgentToken -ne 'demo-agent-token') {
            $existingAgentToken
        } elseif ($node.agentToken) {
            [string]$node.agentToken
        } else {
            Secret $tokenSecret $existingAgentToken
        }
        if (-not $a.Token -or $a.Token -eq 'demo-agent-token') { throw 'A provisioned Agent token is required' }
        $settings=if ($top.monitoringSql -and $top.monitoringSql.username -and $top.monitoringSql.password) {
            $top.monitoringSql
        } elseif ($node.agentSql) {
            $node.agentSql
        } elseif ($node.agentSqlConnectionSecret) {
            @{ connectionStringSecret=$node.agentSqlConnectionSecret }
        } else {
            $top.monitoringSql
        }
        $a.SqlConnectionString=SqlConnection $settings $a.SqlConnectionString; $a.IngestTransport='SqlStoredProcedure'
        $sqlBuilder=New-Object System.Data.SqlClient.SqlConnectionStringBuilder($a.SqlConnectionString)
        $a.RequireIntegratedSqlSecurity=[bool]$sqlBuilder.IntegratedSecurity
        $a.RequireSecureSqlTransport=[bool]$sqlBuilder.Encrypt
        $moduleNames=if ($node.modules -and $node.modules.ContainsKey('WfeAgent')) { $node.modules.WfeAgent }
            elseif ($top.modules -and $top.modules.WfeAgent) { $top.modules.WfeAgent }
            else { @('PerfCounter','IisTraffic','EventLog','Uls','ServiceStatus','AppPool') }
        $a.Modules=Modules $moduleNames 'WfeAgent' $a.Modules
        foreach ($key in @('ProcessMonitoring','ProcessActivity')) {
            if (-not $a.Modules.ContainsKey($key)) { $a.Modules[$key]=@{AllowRemoteOverride=$true} }
        }
        $a.Modules.ProcessMonitoring.Enabled=$true
        $allowCapture=($top.diagnostics -and $top.diagnostics.allowCapture -eq $true)
        $a.Modules.ProcessActivity.Enabled=$allowCapture
        # Preserve existing resource budgets and pressure thresholds during an upgrade.
        # Only the environment's explicit local capture guard overrides the baseline.
        if (-not $a.ProcessActivity) { $a.ProcessActivity=@{} }
        $defaults=@{ SampleSeconds=5; CaptureSeconds=20; CooldownMinutes=10;
            MaximumAutomaticPerHour=4; MaximumCaptureSecondsPerHour=120 }
        foreach ($key in $defaults.Keys) {
            if (-not $a.ProcessActivity.ContainsKey($key)) { $a.ProcessActivity[$key]=$defaults[$key] }
        }
        $a.ProcessActivity.AllowCapture=$allowCapture
        $a.CaptureProcessDumpOnAnomaly=$false
        $serverRole=if ($node.serverRole) { $node.serverRole } else { 'WFE' }
        if ($node.iisLogDirectory) { $a.IisLogDirectory=$node.iisLogDirectory; $a.IisLogRecursive=$true }
        elseif ($serverRole -ne 'APP') { $a.IisLogDirectory='C:\inetpub\logs\LogFiles'; $a.IisLogRecursive=$true }
        if ($node.ulsLogDirectory) { $a.UlsLogDirectory=$node.ulsLogDirectory }
        elseif ($serverRole -ne 'APP') { $a.UlsLogDirectory='C:\Program Files\Common Files\Microsoft Shared\Web Server Extensions\16\LOGS' }
        if ($a.Modules.ContainsKey('UlsErrors') -and $a.Modules.UlsErrors.Enabled -and -not $a.UlsLogDirectory) { throw 'ULS module requires ulsLogDirectory' }
    }
    'SqlCollector' {
        if (-not $config.SqlCollector) { $config.SqlCollector=@{} }
        $a=$config.SqlCollector
        if (-not $node.sqlAgentId -or (-not $node.sqlServerId -and -not $a.SqlServerId)) { throw 'SQL collector identity and provisioned sqlServerId are required' }
        $a.CollectorId=$node.sqlAgentId; $a.CenterBaseUrl=$top.centerBaseUrl
        if ($node.sqlServerId) { $a.SqlServerId=[long]$node.sqlServerId }
        $tokenSecret = if ($node.sqlTokenEnv) { $node.sqlTokenEnv }
            elseif ($node.sqlTokenSecret) { $node.sqlTokenSecret }
            else { "collectors.$($node.sqlAgentId).token" }
        $existingCollectorToken=[string]$a.ControlToken
        $a.ControlToken=if ($BaseConfigPath -and -not [string]::IsNullOrWhiteSpace($existingCollectorToken) -and
            $existingCollectorToken -ne 'demo-agent-token') {
            $existingCollectorToken
        } elseif ($node.sqlToken) {
            [string]$node.sqlToken
        } else {
            Secret $tokenSecret $existingCollectorToken
        }
        if (-not $a.ControlToken -or $a.ControlToken -eq 'demo-agent-token') { throw 'A provisioned SQL collector token is required' }
        $monitoredSql = if ($node.monitoredSql) { $node.monitoredSql }
            elseif ($node.monitoredSqlConnectionSecret) { @{ connectionStringSecret=$node.monitoredSqlConnectionSecret } }
            else { $null }
        $a.ConnectionString=SqlConnection $monitoredSql $a.ConnectionString
        $settings=if ($top.monitoringSql -and $top.monitoringSql.username -and $top.monitoringSql.password) {
            $top.monitoringSql
        } elseif ($node.collectorSql) {
            $node.collectorSql
        } elseif ($node.collectorSqlConnectionSecret) {
            @{ connectionStringSecret=$node.collectorSqlConnectionSecret }
        } else {
            $top.monitoringSql
        }
        $a.MonitoringConnectionString=SqlConnection $settings $a.MonitoringConnectionString
        $sqlBuilder=New-Object System.Data.SqlClient.SqlConnectionStringBuilder($a.MonitoringConnectionString)
        $a.RequireIntegratedWriteSecurity=[bool]$sqlBuilder.IntegratedSecurity
        $a.RequireSecureWriteTransport=[bool]$sqlBuilder.Encrypt
        $sqlModules=if ($top.modules -and $top.modules.SqlCollector) { $top.modules.SqlCollector }
            else { @('Connections','ActiveRequests','Waits','FileIo','SqlPerformance','Diagnostics') }
        $a.Modules=Modules $sqlModules 'SqlCollector' $a.Modules
    }
    'FarmInventory' {
        if (-not $node.farmAgentId) { throw 'farmAgentId is required' }
        $config.CollectorId=$node.farmAgentId; $config.CenterBaseUrl=$top.centerBaseUrl
        $tokenSecret = if ($node.farmTokenEnv) { $node.farmTokenEnv }
            elseif ($node.farmTokenSecret) { $node.farmTokenSecret }
            else { "farms.$($node.farmAgentId).token" }
        $existingFarmToken=[string]$config.Token
        $config.Token=if ($BaseConfigPath -and -not [string]::IsNullOrWhiteSpace($existingFarmToken) -and
            $existingFarmToken -ne 'demo-agent-token') {
            $existingFarmToken
        } elseif ($node.farmToken) {
            [string]$node.farmToken
        } else {
            Secret $tokenSecret $existingFarmToken
        }
        if (-not $config.Token -or $config.Token -eq 'demo-agent-token') { throw 'A provisioned Farm collector token is required' }
        $farmModules=if ($top.modules -and $top.modules.FarmInventory) { @($top.modules.FarmInventory) }
            else { @('Inventory','PlatformHealth') }
        $config.EnableInventorySource=($farmModules -contains 'Inventory')
        $config.EnablePlatformHealthSource=($farmModules -contains 'PlatformHealth')
        if (-not $BaseConfigPath) { $config.EnableIisSource=$false; $config.EnableAuditSource=$false }
        if ($node.siteUrls) { $config.SiteUrls=@($node.siteUrls) }
        if ($node.iisLogDirectories) { $config.IisLogDirectories=@($node.iisLogDirectories) }
    }
}
Write-MonitoringPrivateJson -Path $OutputPath -Value $config
Write-Host "Configuration generated for $NodeName / $Role at $OutputPath (values withheld)"
