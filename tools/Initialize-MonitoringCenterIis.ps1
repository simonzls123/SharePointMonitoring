<#
.SYNOPSIS
Creates the dedicated Center IIS site, application pool and bootstrap config.

.DESCRIPTION
This is the infrastructure step that runs before the one-command application
deployment. It never creates the database or grants SQL permissions.
#>
[CmdletBinding()]
param(
    [string]$EnvironmentPath = 'C:\SharePointMonitoring\environment.json',
    [string]$SecretsPath = 'C:\SharePointMonitoring\deployment-secrets.json',
    [string]$NodeName = $env:COMPUTERNAME,
    [string]$BootstrapRoot = 'C:\SharePointMonitoring\Api',
    [bool]$AutoMigrate = $true,
    [switch]$AllowExistingReleaseSite,
    [switch]$ForceBootstrapConfig,
    [switch]$PlanOnly
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'MonitoringRelease.Common.ps1')

if (-not (Test-Path -LiteralPath $EnvironmentPath -PathType Leaf)) {
    throw "Environment file does not exist: $EnvironmentPath"
}
$topology = Get-Content -LiteralPath $EnvironmentPath -Raw | ConvertFrom-Json
$matches = @($topology.nodes | Where-Object {
    $_.name -ieq $NodeName -or $_.address -ieq $NodeName
})
if ($matches.Count -ne 1) {
    throw "Environment must contain exactly one Center node for '$NodeName'"
}
$node = $matches[0]
if (@($node.roles) -notcontains 'Center') {
    throw "Node '$($node.name)' is not assigned the Center role"
}

$settings = if ($topology.centerIis) { $topology.centerIis } else { [pscustomobject]@{} }
$siteName = if ($settings.siteName) { [string]$settings.siteName } else { 'SharePointMonitoring' }
$poolName = if ($settings.poolName) { [string]$settings.poolName } else { 'MonitoringCenterPool' }
$protocol = if ($settings.protocol) { [string]$settings.protocol } else { 'http' }
$port = if ($settings.port) { [int]$settings.port } else { 5000 }
$hostHeader = if ($settings.hostHeader) { [string]$settings.hostHeader } else { [string]$node.address }
$appPoolAccount = if ($settings.appPoolAccount) { [string]$settings.appPoolAccount } else { $null }
$appPoolPasswordSecret = if ($settings.appPoolPasswordSecret) {
    [string]$settings.appPoolPasswordSecret
} else {
    'centerIis.appPoolPassword'
}

if ($protocol -notin @('http', 'https')) { throw 'centerIis.protocol must be http or https' }
if ($port -lt 1 -or $port -gt 65535) { throw 'centerIis.port must be between 1 and 65535' }

function New-CenterMonitoringConnection($Topology) {
    if (-not $Topology.monitoringSql -or
        [string]::IsNullOrWhiteSpace([string]$Topology.monitoringSql.server) -or
        [string]::IsNullOrWhiteSpace([string]$Topology.monitoringSql.database)) {
        throw 'monitoringSql.server and monitoringSql.database are required'
    }
    $builder = New-Object System.Data.SqlClient.SqlConnectionStringBuilder
    $builder['Data Source'] = [string]$Topology.monitoringSql.server
    $builder['Initial Catalog'] = [string]$Topology.monitoringSql.database
    $builder['Encrypt'] = $true
    $builder['TrustServerCertificate'] = ($Topology.monitoringSql.trustServerCertificate -eq $true)
    $builder['Connect Timeout'] = 15
    if (-not [string]::IsNullOrWhiteSpace([string]$Topology.monitoringSql.username) -and
        -not [string]::IsNullOrWhiteSpace([string]$Topology.monitoringSql.password)) {
        $builder['Integrated Security'] = $false
        $builder['User ID'] = [string]$Topology.monitoringSql.username
        $builder['Password'] = [string]$Topology.monitoringSql.password
        $builder['Persist Security Info'] = $false
    } else {
        $builder['Integrated Security'] = $true
    }
    return $builder.ConnectionString
}

$plan = [ordered]@{
    status = if ($PlanOnly) { 'PLAN_READY' } else { 'PENDING' }
    node = [string]$node.name
    siteName = $siteName
    poolName = $poolName
    protocol = $protocol
    port = $port
    hostHeader = $hostHeader
    bootstrapRoot = [IO.Path]::GetFullPath($BootstrapRoot)
    appPoolAccount = $appPoolAccount
    autoMigrate = [bool]$AutoMigrate
}
if ($PlanOnly) {
    $plan | ConvertTo-Json -Depth 5
    exit 0
}

$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Center IIS preparation requires an elevated Administrator PowerShell session'
}
Import-Module WebAdministration -ErrorAction Stop

$windowsAuthFeature = Get-WindowsFeature -Name Web-Windows-Auth -ErrorAction SilentlyContinue
if ($windowsAuthFeature -and -not $windowsAuthFeature.Installed) {
    Install-WindowsFeature -Name Web-Windows-Auth | Out-Null
}

New-Item -ItemType Directory -Path $BootstrapRoot -Force | Out-Null
$pool = Get-Item "IIS:\AppPools\$poolName" -ErrorAction SilentlyContinue
if (-not $pool) {
    New-WebAppPool -Name $poolName | Out-Null
    $pool = Get-Item "IIS:\AppPools\$poolName"
}
Set-ItemProperty -LiteralPath "IIS:\AppPools\$poolName" -Name managedRuntimeVersion -Value ''

if ($appPoolAccount) {
    $password = [string]$settings.appPoolPassword
    if ([string]::IsNullOrWhiteSpace($password)) {
        $password = Resolve-MonitoringSecretValue -SecretsPath $SecretsPath `
            -Name $appPoolPasswordSecret -Fallback $null
    }
    if ([string]::IsNullOrWhiteSpace($password)) {
        if (-not [Environment]::UserInteractive) {
            throw "Missing Center application-pool password '$appPoolPasswordSecret' in $SecretsPath"
        }
        $secure = Read-Host "Password for Center application-pool account $appPoolAccount" -AsSecureString
        $bstr = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($secure)
        try { $password = [Runtime.InteropServices.Marshal]::PtrToStringBSTR($bstr) }
        finally { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($bstr) }
    }
    Set-ItemProperty -LiteralPath "IIS:\AppPools\$poolName" -Name processModel.identityType -Value 3
    Set-ItemProperty -LiteralPath "IIS:\AppPools\$poolName" -Name processModel.userName -Value $appPoolAccount
    Set-ItemProperty -LiteralPath "IIS:\AppPools\$poolName" -Name processModel.password -Value $password
} else {
    # 4 = ApplicationPoolIdentity. Explicitly replace any inherited/specific-user
    # identity so the one-account deployment never needs an IIS password.
    Set-ItemProperty -LiteralPath "IIS:\AppPools\$poolName" -Name processModel.identityType -Value 4
}

$site = Get-Website -Name $siteName -ErrorAction SilentlyContinue
if (-not $site) {
    $websiteArgs = @{
        Name = $siteName
        PhysicalPath = $BootstrapRoot
        Port = $port
        HostHeader = $hostHeader
        ApplicationPool = $poolName
    }
    if ($protocol -eq 'https') { $websiteArgs.Ssl = $true }
    New-Website @websiteArgs | Out-Null
} else {
    if ([string]$site.ApplicationPool -ne $poolName) {
        throw "Existing site '$siteName' does not use dedicated pool '$poolName'"
    }
    if ([IO.Path]::GetFullPath([Environment]::ExpandEnvironmentVariables([string]$site.PhysicalPath)).TrimEnd('\') -ine
        [IO.Path]::GetFullPath($BootstrapRoot).TrimEnd('\')) {
        $existingSiteRoot = [IO.Path]::GetFullPath(
            [Environment]::ExpandEnvironmentVariables([string]$site.PhysicalPath)).TrimEnd('\', '/')
        $releaseRoot = [IO.Path]::GetFullPath(
            (Join-Path $env:SystemDrive 'SharePointMonitoring\releases\Center')).TrimEnd('\', '/')
        if (-not $AllowExistingReleaseSite -or
            -not $existingSiteRoot.StartsWith($releaseRoot + '\', [StringComparison]::OrdinalIgnoreCase)) {
            throw "Existing site '$siteName' points to $($site.PhysicalPath), expected $BootstrapRoot or a Center release under $releaseRoot"
        }
        $BootstrapRoot = $existingSiteRoot
    }
}

if ($protocol -eq 'https') {
    $thumbprint = ([string]$settings.certificateThumbprint).Replace(' ', '').ToUpperInvariant()
    if (-not $thumbprint) { throw 'centerIis.certificateThumbprint is required for HTTPS' }
    $certificate = Get-ChildItem -LiteralPath "Cert:\LocalMachine\My\$thumbprint" -ErrorAction SilentlyContinue
    if (-not $certificate) { throw "Certificate $thumbprint is not installed in LocalMachine\My" }
    $hostnamePort = if ($hostHeader) { "$hostHeader`:$port" } else { "0.0.0.0`:$port" }
    $existingSsl = @(& netsh http show sslcert hostnameport=$hostnamePort 2>&1)
    $existingHash = $null
    foreach ($line in $existingSsl) {
        $hashMatch = [regex]::Match([string]$line, '(?i)\b[0-9a-f]{40}\b')
        if ($hashMatch.Success) { $existingHash = $hashMatch.Value; break }
    }
    if ($existingHash -and $existingHash.Trim() -ine $thumbprint) {
        throw "HTTPS binding $hostnamePort is already assigned to certificate $existingHash"
    }
    if (-not $existingHash) {
        $netshArgs = @(
            'http', 'add', 'sslcert',
            "hostnameport=$hostnamePort",
            "certhash=$thumbprint",
            'appid={2F0D77D1-67D0-46D1-AA9E-9E3D1AD931AA}',
            'certstorename=MY'
        )
        if ($hostHeader) { $netshArgs += 'sni=1' }
        & netsh @netshArgs | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "Failed to bind certificate to $hostnamePort" }
    }
}

Set-WebConfigurationProperty -PSPath 'MACHINE/WEBROOT/APPHOST' -Location $siteName `
    -Filter 'system.webServer/security/authentication/windowsAuthentication' -Name enabled -Value $false
Set-WebConfigurationProperty -PSPath 'MACHINE/WEBROOT/APPHOST' -Location $siteName `
    -Filter 'system.webServer/security/authentication/anonymousAuthentication' -Name enabled -Value $true

$configPath = Join-Path $BootstrapRoot 'appsettings.json'
if ((Test-Path -LiteralPath $configPath) -and -not $ForceBootstrapConfig) {
    Write-Host "bootstrap-config-existing path=$configPath"
} else {
    $connectionString = if (-not [string]::IsNullOrWhiteSpace([string]$topology.monitoringSql.username) -and
        -not [string]::IsNullOrWhiteSpace([string]$topology.monitoringSql.password)) {
        New-CenterMonitoringConnection $topology
    } else {
        Resolve-MonitoringSecretValue -SecretsPath $SecretsPath -Name 'connections.monitoring' -Required
    }
    $bootstrapConfig = [ordered]@{
        Monitoring = [ordered]@{
            ConnectionString = $connectionString
            Provider = 'sqlserver'
            SeedDemo = $false
            AutoMigrate = [bool]$AutoMigrate
            MigrationBaseline = '01'
            AgentSideAggregation = $true
            DisableNegotiateAuth = $true
        }
    }
    $readAccounts = @()
    if ($appPoolAccount) { $readAccounts += $appPoolAccount }
    Write-MonitoringPrivateJson -Path $configPath -Value $bootstrapConfig -ReadAccounts $readAccounts
}

if ((Get-Website -Name $siteName).State -ne 'Started') { Start-Website -Name $siteName }
if ((Get-WebAppPoolState -Name $poolName).Value -ne 'Started') { Start-WebAppPool -Name $poolName }

$siteReadIdentity = if ($appPoolAccount) { $appPoolAccount } else { "IIS AppPool\$poolName" }
& icacls $BootstrapRoot /grant "${siteReadIdentity}:(OI)(CI)RX" | Out-Null
if ($LASTEXITCODE -ne 0) { throw "Cannot grant Center site read access to $siteReadIdentity" }
$siteSettingsPath = Join-Path $BootstrapRoot 'appsettings.json'
if (Test-Path -LiteralPath $siteSettingsPath -PathType Leaf) {
    & icacls $siteSettingsPath /grant "${siteReadIdentity}:RX" | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Cannot grant Center configuration read access to $siteReadIdentity" }
}

$plan.status = 'PASS'
$plan.config = (Resolve-Path -LiteralPath $configPath).ProviderPath
$plan | ConvertTo-Json -Depth 5
exit 0
