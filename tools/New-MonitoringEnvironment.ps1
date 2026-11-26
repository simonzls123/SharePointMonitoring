<#
.SYNOPSIS
Expands the short user-editable input into the complete environment file.

.DESCRIPTION
Only site-specific values belong in the input file. Ports, module lists,
retention and standard SharePoint log paths are filled by this tool.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$InputPath,
    [Parameter(Mandatory)][string]$OutputPath
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'MonitoringRelease.Common.ps1')

function Read-JsonFile([string]$Path) {
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) {
        throw "Input file does not exist: $Path"
    }
    return Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json
}

function Require-Text([string]$Value, [string]$Name) {
    if ([string]::IsNullOrWhiteSpace($Value) -or $Value -match '<[^>]+>') {
        throw "Fill '$Name' in the input file before generating environment.json"
    }
    return $Value.Trim()
}

$deploymentInput = Read-JsonFile $InputPath
$environmentName = Require-Text ([string]$deploymentInput.environmentName) 'environmentName'
$centerBaseUrl = Require-Text ([string]$deploymentInput.centerBaseUrl) 'centerBaseUrl'
$centerUri = [uri]$centerBaseUrl
if (-not $centerUri.IsAbsoluteUri -or $centerUri.Scheme -notin @('http', 'https')) {
    throw 'centerBaseUrl must be an absolute HTTP(S) URL'
}
$sqlServer = Require-Text ([string]$deploymentInput.monitoringSql.server) 'monitoringSql.server'
$sqlDatabase = Require-Text ([string]$deploymentInput.monitoringSql.database) 'monitoringSql.database'
$sqlUsername = Require-Text ([string]$deploymentInput.monitoringSql.username) 'monitoringSql.username'
$sqlPassword = Require-Text ([string]$deploymentInput.monitoringSql.password) 'monitoringSql.password'
$serviceAccount = if ($deploymentInput.serviceAccount.username) {
    Require-Text ([string]$deploymentInput.serviceAccount.username) 'serviceAccount.username'
} else {
    'LocalSystem'
}
$servicePassword = [string]$deploymentInput.serviceAccount.password
if ($serviceAccount -notin @('LocalSystem', 'NT AUTHORITY\SYSTEM') -and
    [string]::IsNullOrWhiteSpace($servicePassword)) {
    throw 'serviceAccount.password is required when serviceAccount.username is not LocalSystem'
}

$siteName = if ($deploymentInput.centerIis.siteName) { [string]$deploymentInput.centerIis.siteName } else { 'SharePointMonitoring' }
$poolName = if ($deploymentInput.centerIis.poolName) { [string]$deploymentInput.centerIis.poolName } else { 'MonitoringCenterPool' }
$protocol = if ($deploymentInput.centerIis.protocol) { [string]$deploymentInput.centerIis.protocol } else { 'http' }
$port = if ($deploymentInput.centerIis.port) { [int]$deploymentInput.centerIis.port } else { 5000 }
$hostHeader = if ($deploymentInput.centerIis.hostHeader) {
    Require-Text ([string]$deploymentInput.centerIis.hostHeader) 'centerIis.hostHeader'
} else {
    $centerUri.Host
}
$certificateThumbprint = [string]$deploymentInput.centerIis.certificateThumbprint
if ($protocol -eq 'https') {
    $certificateThumbprint = Require-Text $certificateThumbprint 'centerIis.certificateThumbprint'
} else {
    $certificateThumbprint = ''
}
$appPoolAccount = [string]$deploymentInput.centerIis.appPoolAccount
if ($appPoolAccount -match '^<.*>$') { throw "Set centerIis.appPoolAccount to an empty string for ApplicationPoolIdentity" }
$appPoolPassword = [string]$deploymentInput.centerIis.appPoolPassword
if (-not [string]::IsNullOrWhiteSpace($appPoolAccount) -and [string]::IsNullOrWhiteSpace($appPoolPassword)) {
    throw 'centerIis.appPoolPassword is required only when appPoolAccount is not empty'
}

$nodes = New-Object System.Collections.Generic.List[object]
$seenNames = @{}
foreach ($source in @($deploymentInput.nodes)) {
    $name = Require-Text ([string]$source.name) 'nodes[].name'
    if ($seenNames.ContainsKey($name)) { throw "Duplicate node name: $name" }
    $seenNames[$name] = $true
    $address = if ($source.address) { Require-Text ([string]$source.address) "nodes[$name].address" } else { $name }
    $roles = @($source.roles)
    if ($roles.Count -eq 0) { throw "Node '$name' has no roles" }
    $node = [ordered]@{
        name = $name
        address = $address
        roles = $roles
    }
    if ($roles -contains 'WfeAgent') {
        $node.agentId = if ($source.agentId) { Require-Text ([string]$source.agentId) "nodes[$name].agentId" } else { $name }
        $node.serverRole = if ($source.serverRole) { Require-Text ([string]$source.serverRole) "nodes[$name].serverRole" } else { 'WFE' }
        if ($node.serverRole -ne 'APP') {
            $node.iisLogDirectory = if ($source.iisLogDirectory) {
                Require-Text ([string]$source.iisLogDirectory) "nodes[$name].iisLogDirectory"
            } else {
                'C:\inetpub\logs\LogFiles'
            }
            $node.ulsLogDirectory = if ($source.ulsLogDirectory) {
                Require-Text ([string]$source.ulsLogDirectory) "nodes[$name].ulsLogDirectory"
            } else {
                'C:\Program Files\Common Files\Microsoft Shared\Web Server Extensions\16\LOGS'
            }
        }
    }
    if ($roles -contains 'SqlCollector') {
        $node.sqlAgentId = if ($source.sqlAgentId) { Require-Text ([string]$source.sqlAgentId) "nodes[$name].sqlAgentId" } else { $name }
        $sourceSqlServer = Require-Text ([string]$source.monitoredSqlServer) "nodes[$name].monitoredSqlServer"
        $sourceSqlDatabase = if ($source.monitoredSqlDatabase) {
            Require-Text ([string]$source.monitoredSqlDatabase) "nodes[$name].monitoredSqlDatabase"
        } else {
            'master'
        }
        $node.sqlServerId = 0
        $node.monitoredSql = [ordered]@{
            server = $sourceSqlServer
            database = $sourceSqlDatabase
            username = $sqlUsername
            password = $sqlPassword
            integratedSecurity = $false
            trustServerCertificate = if ($null -ne $source.monitoredSqlTrustServerCertificate) {
                ($source.monitoredSqlTrustServerCertificate -eq $true)
            } else {
                $true
            }
        }
    }
    if ($roles -contains 'FarmInventory') {
        $node.farmAgentId = if ($source.farmAgentId) {
            Require-Text ([string]$source.farmAgentId) "nodes[$name].farmAgentId"
        } else {
            "ACCESS-$name"
        }
        $siteUrls = @($source.siteUrls | ForEach-Object { Require-Text ([string]$_) "nodes[$name].siteUrls" })
        if ($siteUrls.Count -eq 0) { throw "Farm node '$name' requires at least one siteUrls value" }
        $node.siteUrls = $siteUrls
        if ($source.iisLogDirectories) {
            $node.iisLogDirectories = @($source.iisLogDirectories | ForEach-Object {
                Require-Text ([string]$_) "nodes[$name].iisLogDirectories"
            })
        }
    }
    $nodes.Add([pscustomobject]$node)
}

$environment = [ordered]@{
    environmentName = $environmentName
    environmentId = if ($deploymentInput.environmentId) { [long]$deploymentInput.environmentId } else { 1 }
    centerBaseUrl = $centerBaseUrl
    monitoringSql = [ordered]@{
        server = $sqlServer
        database = $sqlDatabase
        username = $sqlUsername
        password = $sqlPassword
        integratedSecurity = $false
        trustServerCertificate = ($deploymentInput.monitoringSql.trustServerCertificate -eq $true)
    }
    serviceAccount = [ordered]@{
        username = $serviceAccount
        password = if ($serviceAccount -in @('LocalSystem', 'NT AUTHORITY\SYSTEM')) { '' } else { $servicePassword }
    }
    centerIis = [ordered]@{
        siteName = $siteName
        poolName = $poolName
        protocol = $protocol
        port = $port
        hostHeader = $hostHeader
        certificateThumbprint = $certificateThumbprint
        appPoolAccount = $appPoolAccount
        appPoolPassword = $appPoolPassword
        enableWindowsAuthentication = $false
        preserveWebPaths = @('hosting', 'sps-archived-open.js')
    }
    diagnostics = [ordered]@{
        allowCapture = $false
        operators = @()
        operatorGroups = @()
    }
    retention = [ordered]@{
        minuteDays = 90
        fiveMinuteDays = 45
        hourlyDays = 730
        dailyDays = 1095
    }
    modules = [ordered]@{
        WfeAgent = @('PerfCounter', 'IisTraffic', 'EventLog', 'Uls', 'ServiceStatus', 'AppPool')
        SqlCollector = @('Connections', 'ActiveRequests', 'Waits', 'FileIo', 'SqlPerformance', 'Diagnostics')
        FarmInventory = @('Inventory', 'PlatformHealth')
    }
    nodes = @($nodes.ToArray())
}

Write-MonitoringPrivateJson -Path $OutputPath -Value $environment
[pscustomobject]@{
    status = 'PASS'
    output = (Resolve-Path -LiteralPath $OutputPath).ProviderPath
    nodes = @($nodes | ForEach-Object { $_ }).Count
} | ConvertTo-Json
exit 0
