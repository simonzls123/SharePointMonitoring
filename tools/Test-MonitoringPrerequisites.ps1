<#
.SYNOPSIS
Checks whether one monitoring node is ready for an empty-environment install.

.DESCRIPTION
Reads the environment topology, discovers the roles assigned to the local node,
and checks the operating system, PowerShell, .NET runtime, IIS, SharePoint
prerequisites, log paths, disk space and optional SQL connectivity.

The script is read-only. It never installs features, changes services or writes
to SQL Server. A JSON report is written for deployment evidence.
#>
[CmdletBinding()]
param(
    [string]$EnvironmentPath,
    [string]$SecretsPath = 'C:\SharePointMonitoring\deployment-secrets.json',
    [string]$NodeName = $env:COMPUTERNAME,
    [ValidateSet('Center', 'Worker', 'WfeAgent', 'SqlCollector', 'FarmInventory')]
    [string[]]$Roles,
    [switch]$RequireSql,
    [int]$MinimumFreeGiB = 5,
    [string]$OutputPath
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'MonitoringRelease.Common.ps1')

$checks = New-Object System.Collections.Generic.List[object]

function Add-Check {
    param(
        [Parameter(Mandatory)][string]$Name,
        [Parameter(Mandatory)][bool]$Pass,
        [string]$Detail,
        [ValidateSet('required', 'recommended', 'info')]
        [string]$Severity = 'required'
    )
    $checks.Add([pscustomobject]@{
        name = $Name
        pass = $Pass
        severity = $Severity
        detail = $Detail
    })
}

function Test-ElevatedAdministrator {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object Security.Principal.WindowsPrincipal($identity)
    return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Get-DotNetRuntimeText {
    $candidates = @()
    $command = Get-Command dotnet.exe -ErrorAction SilentlyContinue
    if ($command) { $candidates += $command.Source }
    $candidates += (Join-Path $env:ProgramFiles 'dotnet\dotnet.exe')
    foreach ($candidate in @($candidates | Select-Object -Unique)) {
        if ($candidate -and (Test-Path -LiteralPath $candidate -PathType Leaf)) {
            try {
                $text = (& $candidate --list-runtimes 2>&1 | Out-String)
                if ($LASTEXITCODE -eq 0) {
                    return [pscustomobject]@{ path = $candidate; text = $text }
                }
            } catch {
                # A broken installation is reported by the caller as missing.
            }
        }
    }
    return [pscustomobject]@{ path = $null; text = '' }
}

function Resolve-ExpandedPath([string]$Path) {
    if ([string]::IsNullOrWhiteSpace($Path)) { return $null }
    return [Environment]::ExpandEnvironmentVariables($Path)
}

function Get-NodeModules($Topology, $Node, [string]$Role) {
    $value = $null
    if ($Node -and $Node.modules -and $Node.modules.PSObject.Properties[$Role]) {
        $value = $Node.modules.PSObject.Properties[$Role].Value
    } elseif ($Topology.modules -and $Topology.modules.PSObject.Properties[$Role]) {
        $value = $Topology.modules.PSObject.Properties[$Role].Value
    }
    return @($value)
}

function Test-SecretConnection {
    param(
        [string]$Name,
        [string]$Description
    )
    if ([string]::IsNullOrWhiteSpace($Name)) {
        Add-Check "sql_$Description" $false 'No secret reference is configured' 'info'
        return
    }
    $connectionString = Resolve-MonitoringSecretValue -SecretsPath $SecretsPath `
        -Name $Name -Fallback $null
    if ([string]::IsNullOrWhiteSpace($connectionString)) {
        Add-Check "sql_$Description" (-not $RequireSql) `
            "Secret '$Name' is not available yet" ($(if ($RequireSql) { 'required' } else { 'info' })) | Out-Null
        return
    }

    $connection = New-Object System.Data.SqlClient.SqlConnection
    try {
        $builder = New-Object System.Data.SqlClient.SqlConnectionStringBuilder($connectionString)
        $connection.ConnectionString = $builder.ConnectionString
        $connection.Open()
        $command = $connection.CreateCommand()
        $command.CommandText = 'SELECT DB_NAME()'
        $command.CommandTimeout = 10
        try {
            $database = [string]$command.ExecuteScalar()
        } finally {
            $command.Dispose()
        }
        Add-Check "sql_$Description" $true "Connected to database '$database'" 'required'
    } catch {
        Add-Check "sql_$Description" (-not $RequireSql) `
            ('Connection failed: ' + $_.Exception.Message) `
            ($(if ($RequireSql) { 'required' } else { 'recommended' })) | Out-Null
    } finally {
        if ($connection) { $connection.Dispose() }
    }
}

$isWindowsHost = $env:OS -eq 'Windows_NT'
Add-Check 'windows_os' $isWindowsHost ([Environment]::OSVersion.VersionString) 'required'
if ($isWindowsHost) {
    Add-Check 'windows_x64' ([Environment]::Is64BitOperatingSystem) 'The release contains win-x64 binaries' 'required'
    $build = [Environment]::OSVersion.Version.Build
    Add-Check 'windows_server_build' ($build -ge 14393) `
        ("Build {0}; Windows Server 2019/2022 is the tested baseline" -f $build) 'required'
    if ($build -lt 17763) {
        Add-Check 'supported_windows_baseline' $false `
            'Windows Server 2016 is inside the design range but is not a signed deployment baseline' 'recommended'
    } else {
        Add-Check 'supported_windows_baseline' $true 'Windows Server 2019 or newer' 'recommended'
    }
}
Add-Check 'powershell_version' ($PSVersionTable.PSVersion -ge [version]'5.1') `
    ("PowerShell {0}" -f $PSVersionTable.PSVersion) 'required'
Add-Check 'administrator_session' (Test-ElevatedAdministrator) `
    'Run deployment and prerequisite installation from an elevated PowerShell session' 'required'

$freeGiB = [math]::Round((Get-PSDrive -Name (Split-Path -Qualifier $env:ProgramData).TrimEnd(':')).Free / 1GB, 2)
Add-Check 'programdata_free_space' ($freeGiB -ge $MinimumFreeGiB) `
    ("{0:N2} GiB free; minimum configured is {1} GiB" -f $freeGiB, $MinimumFreeGiB) 'required'

$topology = $null
$node = $null
$selectedRoles = if ($Roles -and @($Roles).Count -gt 0) { @($Roles) } else { @() }
if ($EnvironmentPath) {
    if (-not (Test-Path -LiteralPath $EnvironmentPath -PathType Leaf)) {
        throw "Environment file does not exist: $EnvironmentPath"
    }
    $topology = Get-Content -LiteralPath $EnvironmentPath -Raw | ConvertFrom-Json
    $matches = @($topology.nodes | Where-Object {
        $_.name -ieq $NodeName -or $_.address -ieq $NodeName
    })
    Add-Check 'environment_node' ($matches.Count -eq 1) `
        ("Found {0} matching nodes for '{1}'" -f $matches.Count, $NodeName) 'required'
    if ($matches.Count -eq 1) {
        $node = $matches[0]
        $assignedRoles = @($node.roles)
        if ($selectedRoles.Count -eq 0) {
            $selectedRoles = $assignedRoles
        } else {
            $invalid = @($selectedRoles | Where-Object { $assignedRoles -notcontains $_ })
            Add-Check 'requested_roles_assigned' ($invalid.Count -eq 0) `
                ("Invalid requested roles: {0}" -f ($invalid -join ', ')) 'required'
        }
    }
}

$selectedRoles = @($selectedRoles | Select-Object -Unique)
Add-Check 'roles_discovered' ($selectedRoles.Count -gt 0) ($selectedRoles -join ', ') 'required'

$dotnet = Get-DotNetRuntimeText
$core10 = $dotnet.text -match '(?m)^Microsoft\.NETCore\.App\s+10\.'
$aspNet10 = $dotnet.text -match '(?m)^Microsoft\.AspNetCore\.App\s+10\.'
$needsCore = @($selectedRoles | Where-Object { $_ -in @('Center', 'Worker', 'WfeAgent', 'SqlCollector') }).Count -gt 0
if ($needsCore) {
    Add-Check 'dotnet10_core_runtime' $core10 `
        ($(if ($dotnet.path) { $dotnet.path } else { 'dotnet.exe was not found' })) 'required'
}
if ($selectedRoles -contains 'Center') {
    Add-Check 'dotnet10_aspnet_runtime' $aspNet10 `
        ($(if ($dotnet.path) { $dotnet.path } else { 'dotnet.exe was not found' })) 'required'
    $ancm = Join-Path $env:ProgramFiles 'IIS\Asp.Net Core Module\V2\aspnetcorev2.dll'
    Add-Check 'iis_aspnetcore_module_v2' (Test-Path -LiteralPath $ancm -PathType Leaf) `
        $ancm 'required'
    $iisService = Get-Service -Name W3SVC -ErrorAction SilentlyContinue
    Add-Check 'iis_w3svc' ($iisService -and $iisService.Status -eq 'Running') `
        ($(if ($iisService) { [string]$iisService.Status } else { 'IIS W3SVC is not installed' })) 'required'
    if (Get-Command Get-WindowsFeature -ErrorAction SilentlyContinue) {
        foreach ($featureName in @('Web-Server', 'Web-Windows-Auth', 'Web-Static-Content')) {
            $feature = Get-WindowsFeature -Name $featureName -ErrorAction SilentlyContinue
            Add-Check ("iis_feature_" + $featureName.ToLowerInvariant().Replace('-', '_')) `
                ($feature -and $feature.Installed) $featureName 'required'
        }
    }
}

if ($topology -and $selectedRoles -contains 'Center') {
    $siteName = if ($topology.centerIis.siteName) { [string]$topology.centerIis.siteName } else { 'SharePointMonitoring' }
    if (Get-Module -ListAvailable -Name WebAdministration) {
        Import-Module WebAdministration -ErrorAction SilentlyContinue
        $site = Get-Website -Name $siteName -ErrorAction SilentlyContinue
        Add-Check 'center_iis_site_state' `
            ($null -eq $site -or $site.State -eq 'Started') `
            ($(if ($site) { "Existing site state: $($site.State)" } else { 'Site does not exist yet; the IIS preparation script will create it' })) `
            'info'
    }
    if ([string]$topology.centerIis.protocol -eq 'https') {
        $thumbprint = ([string]$topology.centerIis.certificateThumbprint).Replace(' ', '').ToUpperInvariant()
        $certificate = if ($thumbprint) {
            Get-ChildItem -LiteralPath "Cert:\LocalMachine\My\$thumbprint" -ErrorAction SilentlyContinue
        } else {
            $null
        }
        Add-Check 'center_https_certificate' ($null -ne $certificate) `
            ($(if ($thumbprint) { "Thumbprint $thumbprint" } else { 'Certificate thumbprint is empty' })) 'required'
    }
}

if ($node -and $selectedRoles -contains 'WfeAgent') {
    $wfeModules = Get-NodeModules $topology $node 'WfeAgent'
    $serverRole = if ($node.serverRole) { [string]$node.serverRole } else { 'WFE' }
    Add-Check 'wfe_server_role' ($serverRole -in @('WFE', 'APP')) `
        "serverRole=$serverRole" 'required'
    if ($wfeModules -contains 'IisTraffic' -or $wfeModules -contains 'PerfCounter') {
        $iisLogPath = Resolve-ExpandedPath ([string]$node.iisLogDirectory)
        Add-Check 'wfe_iis_log_directory' `
            ($iisLogPath -and (Test-Path -LiteralPath $iisLogPath -PathType Container)) `
            ($(if ($iisLogPath) { $iisLogPath } else { 'iisLogDirectory is empty' })) 'required'
    }
    if ($wfeModules -contains 'Uls') {
        $ulsPath = Resolve-ExpandedPath ([string]$node.ulsLogDirectory)
        Add-Check 'wfe_uls_log_directory' `
            ($ulsPath -and (Test-Path -LiteralPath $ulsPath -PathType Container)) `
            ($(if ($ulsPath) { $ulsPath } else { 'ulsLogDirectory is empty' })) 'required'
    }
}

if ($selectedRoles -contains 'FarmInventory') {
    try {
        $netRelease = [int](Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full' -Name Release -ErrorAction Stop).Release
    } catch {
        $netRelease = 0
    }
    Add-Check 'netframework_472_or_newer' ($netRelease -ge 461808) `
        ("Release={0}" -f $netRelease) 'required'
    $sharePointAssembly = Join-Path $env:ProgramFiles `
        'Common Files\Microsoft Shared\Web Server Extensions\16\ISAPI\Microsoft.SharePoint.dll'
    Add-Check 'sharepoint_2019_som' (Test-Path -LiteralPath $sharePointAssembly -PathType Leaf) `
        $sharePointAssembly 'required'
}

if ($topology -and $node) {
    if ($selectedRoles -contains 'Center' -or $selectedRoles -contains 'Worker') {
        Test-SecretConnection 'connections.monitoring' 'monitoring_center_worker'
    }
    if ($selectedRoles -contains 'WfeAgent') {
        $agentSecret = [string]$node.agentSqlConnectionSecret
        if (-not $agentSecret) {
            $agentId = if ($node.agentId) { [string]$node.agentId } else { [string]$node.name }
            $agentSecret = "agents.$agentId.sqlConnectionString"
        }
        Test-SecretConnection $agentSecret 'wfe_agent'
    }
    if ($selectedRoles -contains 'SqlCollector') {
        $collectorSecret = [string]$node.collectorSqlConnectionSecret
        $collectorId = if ($node.sqlAgentId) { [string]$node.sqlAgentId } else { [string]$node.name }
        if (-not $collectorSecret) {
            $collectorSecret = "collectors.$collectorId.monitoringConnectionString"
        }
        Test-SecretConnection $collectorSecret 'sql_collector_monitoring'
        $sourceSecret = if ($node.monitoredSql.connectionStringSecret) {
            [string]$node.monitoredSql.connectionStringSecret
        } else {
            "collectors.$collectorId.sourceConnectionString"
        }
        Test-SecretConnection $sourceSecret 'sql_collector_source'
    }
}

$requiredFailures = @($checks | Where-Object { $_.severity -eq 'required' -and -not $_.pass })
$recommendedFailures = @($checks | Where-Object { $_.severity -eq 'recommended' -and -not $_.pass })
$status = if ($requiredFailures.Count -gt 0) {
    'FAIL'
} elseif ($recommendedFailures.Count -gt 0) {
    'PASS_WITH_WARNINGS'
} else {
    'PASS'
}

$checks | Format-Table name, pass, severity, detail -AutoSize | Out-Host

if (-not $OutputPath) {
    $reportRoot = Join-Path $env:ProgramData 'SharePointMonitoring\prerequisite-reports'
    New-Item -ItemType Directory -Path $reportRoot -Force | Out-Null
    $OutputPath = Join-Path $reportRoot (
        (Get-Date).ToString('yyyyMMdd-HHmmss') + '-' + $NodeName + '.json')
}
$report = [ordered]@{
    status = $status
    checkedUtc = [DateTime]::UtcNow.ToString('o')
    node = $NodeName
    environmentPath = $EnvironmentPath
    roles = $selectedRoles
    checks = $checks.ToArray()
}
$reportParent = Split-Path -Parent ([IO.Path]::GetFullPath($OutputPath))
New-Item -ItemType Directory -Path $reportParent -Force | Out-Null
$report | ConvertTo-Json -Depth 10 |
    Set-Content -LiteralPath $OutputPath -Encoding UTF8
Write-Host ("prerequisite-report status={0} path={1}" -f $status, $OutputPath)

if ($requiredFailures.Count -gt 0) { exit 1 }
exit 0
