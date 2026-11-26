<#
.SYNOPSIS
Installs the local Windows/IIS/.NET 10 prerequisites from the delivery kit.

.DESCRIPTION
The script uses the Microsoft .NET 10 Hosting Bundle bundled under the kit's
prerequisites directory, verifies its SHA-256 value, enables the IIS features
needed by Center, and rechecks the installed runtimes.

It does not install SQL Server, SharePoint, a SharePoint certificate, a domain
account or any service. Those remain explicit infrastructure prerequisites.
#>
[CmdletBinding()]
param(
    [string]$EnvironmentPath,
    [string]$NodeName = $env:COMPUTERNAME,
    [ValidateSet('Center', 'Worker', 'WfeAgent', 'SqlCollector', 'FarmInventory')]
    [string[]]$Roles,
    [string]$RuntimeInstallerPath,
    [string]$ExpectedSha256,
    [switch]$InstallIisFeatures,
    [switch]$PlanOnly
)

$ErrorActionPreference = 'Stop'

function Test-AdministratorSession {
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
                # Report as missing below.
            }
        }
    }
    return [pscustomobject]@{ path = $null; text = '' }
}

if (-not (Test-AdministratorSession)) {
    throw 'Run this script from an elevated Administrator PowerShell session'
}

$selectedRoles = if ($Roles -and @($Roles).Count -gt 0) { @($Roles) } else { @() }
if ($EnvironmentPath) {
    if (-not (Test-Path -LiteralPath $EnvironmentPath -PathType Leaf)) {
        throw "Environment file does not exist: $EnvironmentPath"
    }
    $topology = Get-Content -LiteralPath $EnvironmentPath -Raw | ConvertFrom-Json
    $matches = @($topology.nodes | Where-Object {
        $_.name -ieq $NodeName -or $_.address -ieq $NodeName
    })
    if ($matches.Count -ne 1) {
        throw "Environment must contain exactly one node named or addressed as '$NodeName'"
    }
    if ($selectedRoles.Count -eq 0) { $selectedRoles = @($matches[0].roles) }
    $assigned = @($matches[0].roles)
    $invalid = @($selectedRoles | Where-Object { $assigned -notcontains $_ })
    if ($invalid.Count -gt 0) {
        throw "Roles are not assigned to '$NodeName': $($invalid -join ', ')"
    }
}
if ($selectedRoles.Count -eq 0) {
    throw 'Pass -EnvironmentPath or -Roles so the script can determine prerequisites'
}

$needsDotNet10 = @($selectedRoles | Where-Object {
    $_ -in @('Center', 'Worker', 'WfeAgent', 'SqlCollector')
}).Count -gt 0
$needsIis = ($InstallIisFeatures -or $selectedRoles -contains 'Center')
$runtime = Get-DotNetRuntimeText
$core10 = $runtime.text -match '(?m)^Microsoft\.NETCore\.App\s+10\.'
$aspNet10 = $runtime.text -match '(?m)^Microsoft\.AspNetCore\.App\s+10\.'
$installRuntime = $needsDotNet10 -and (-not $core10 -or (($selectedRoles -contains 'Center') -and -not $aspNet10))

if (-not $RuntimeInstallerPath) {
    $kitRoot = Split-Path -Parent $PSScriptRoot
    $RuntimeInstallerPath = Join-Path $kitRoot 'prerequisites\dotnet-hosting-10.0.10-win.exe'
}
if (-not $ExpectedSha256 -and $RuntimeInstallerPath) {
    $sidecar = $RuntimeInstallerPath + '.sha256'
    if (Test-Path -LiteralPath $sidecar -PathType Leaf) {
        $line = (Get-Content -LiteralPath $sidecar -Raw).Trim()
        $match = [regex]::Match($line, '(?i)^([0-9a-f]{64})(?:\s|$)')
        if ($match.Success) { $ExpectedSha256 = $match.Groups[1].Value.ToLowerInvariant() }
    }
}

$actions = New-Object System.Collections.Generic.List[string]
if ($needsIis) { $actions.Add('enable IIS/WindowsAuthentication features') }
if ($installRuntime) { $actions.Add('install Microsoft .NET 10 Hosting Bundle') }

$result = [ordered]@{
    status = if ($PlanOnly) { 'PLAN_READY' } else { 'PASS' }
    node = $NodeName
    roles = $selectedRoles
    dotnetRuntimePath = $runtime.path
    dotnet10CoreInstalled = $core10
    dotnet10AspNetInstalled = $aspNet10
    runtimeInstaller = $RuntimeInstallerPath
    runtimeHash = $ExpectedSha256
    rebootRequired = $false
    actions = @($actions)
}

if ($PlanOnly) {
    $result | ConvertTo-Json -Depth 6
    exit 0
}

$rebootRequired = $false
if ($needsIis) {
    if (-not (Get-Command Install-WindowsFeature -ErrorAction SilentlyContinue)) {
        throw 'Install-WindowsFeature is unavailable; run this script on Windows Server'
    }
    $features = @(
        'Web-Server',
        'Web-Common-Http',
        'Web-Static-Content',
        'Web-Default-Doc',
        'Web-Http-Errors',
        'Web-Http-Logging',
        'Web-Request-Monitor',
        'Web-Filtering',
        'Web-Windows-Auth',
        'Web-Mgmt-Console'
    )
    $featureResult = Install-WindowsFeature -Name $features -IncludeManagementTools
    if ($featureResult.ExitCode -notin @(0, 3010)) {
        throw "IIS feature installation failed with exit code $($featureResult.ExitCode)"
    }
    if ($featureResult.RestartNeeded -eq 'Yes' -or $featureResult.ExitCode -eq 3010) {
        $rebootRequired = $true
    }
    Set-Service -Name W3SVC -StartupType Automatic -ErrorAction SilentlyContinue
    if ((Get-Service -Name W3SVC).Status -ne 'Running') { Start-Service -Name W3SVC }
}

if ($installRuntime) {
    if (-not (Test-Path -LiteralPath $RuntimeInstallerPath -PathType Leaf)) {
        throw "Bundled .NET 10 Hosting Bundle was not found: $RuntimeInstallerPath"
    }
    if (-not $ExpectedSha256 -or $ExpectedSha256 -notmatch '^[0-9a-fA-F]{64}$') {
        throw 'A valid SHA-256 value is required before installing the runtime'
    }
    $actualHash = (Get-FileHash -LiteralPath $RuntimeInstallerPath -Algorithm SHA256).Hash
    if ($actualHash -ine $ExpectedSha256) {
        throw "Hosting Bundle hash mismatch. Expected $ExpectedSha256, actual $actualHash"
    }
    $process = Start-Process -FilePath $RuntimeInstallerPath `
        -ArgumentList @('/install', '/quiet', '/norestart') `
        -Wait -PassThru -WindowStyle Hidden
    if ($process.ExitCode -notin @(0, 3010, 1641)) {
        throw "Hosting Bundle installation failed with exit code $($process.ExitCode)"
    }
    if ($process.ExitCode -in @(3010, 1641)) { $rebootRequired = $true }

    $runtime = Get-DotNetRuntimeText
    $core10 = $runtime.text -match '(?m)^Microsoft\.NETCore\.App\s+10\.'
    $aspNet10 = $runtime.text -match '(?m)^Microsoft\.AspNetCore\.App\s+10\.'
    if (-not $core10 -or (($selectedRoles -contains 'Center') -and -not $aspNet10)) {
        throw 'The runtime installer completed but .NET 10 verification still failed'
    }
}

if ($selectedRoles -contains 'Center') {
    $ancm = Join-Path $env:ProgramFiles 'IIS\Asp.Net Core Module\V2\aspnetcorev2.dll'
    if (-not (Test-Path -LiteralPath $ancm -PathType Leaf)) {
        throw "ASP.NET Core Module V2 is missing after installation: $ancm"
    }
}

$result.status = 'PASS'
$result.dotnetRuntimePath = $runtime.path
$result.dotnet10CoreInstalled = $core10
$result.dotnet10AspNetInstalled = $aspNet10
$result.rebootRequired = $rebootRequired
$result | ConvertTo-Json -Depth 6
if ($rebootRequired) {
    Write-Host 'A Windows restart is required before deploying the monitoring roles.'
}
exit 0
