<#
.SYNOPSIS
Disables automatic schema migration after the first successful Center install.

.DESCRIPTION
Finds the configured Center IIS site, updates only Monitoring.AutoMigrate in its
current appsettings.json, keeps a timestamped backup, restarts the dedicated
application pool and verifies that the value is false.

This is a post-initialization hardening step. Database binary rollback remains a
separate DBA decision.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$EnvironmentPath,
    [string]$NodeName = $env:COMPUTERNAME,
    [string]$BackupRoot = 'C:\ProgramData\SharePointMonitoring\ConfigBackups',
    [switch]$PlanOnly
)

$ErrorActionPreference = 'Stop'

function Test-AdministratorSession {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object Security.Principal.WindowsPrincipal($identity)
    return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

if (-not (Test-AdministratorSession)) {
    throw 'Run this script from an elevated Administrator PowerShell session'
}
if (-not (Test-Path -LiteralPath $EnvironmentPath -PathType Leaf)) {
    throw "Environment file does not exist: $EnvironmentPath"
}
$topology = Get-Content -LiteralPath $EnvironmentPath -Raw | ConvertFrom-Json
$matches = @($topology.nodes | Where-Object {
    $_.name -ieq $NodeName -or $_.address -ieq $NodeName
})
if ($matches.Count -ne 1 -or @($matches[0].roles) -notcontains 'Center') {
    throw "Node '$NodeName' is not the configured Center node"
}

$siteName = if ($topology.centerIis.siteName) { [string]$topology.centerIis.siteName } else { 'SharePointMonitoring' }
$poolName = if ($topology.centerIis.poolName) { [string]$topology.centerIis.poolName } else { 'MonitoringCenterPool' }

if (-not (Get-Module -ListAvailable -Name WebAdministration)) {
    throw 'The IIS WebAdministration module is not available'
}
Import-Module WebAdministration -ErrorAction Stop
$site = Get-Website -Name $siteName -ErrorAction SilentlyContinue
if (-not $site) { throw "IIS site '$siteName' does not exist" }
if ([string]$site.ApplicationPool -ine $poolName) {
    throw "IIS site '$siteName' does not use expected pool '$poolName'"
}

$physicalPath = [IO.Path]::GetFullPath(
    [Environment]::ExpandEnvironmentVariables([string]$site.PhysicalPath)).TrimEnd('\', '/')
$configPath = Join-Path $physicalPath 'appsettings.json'
if (-not (Test-Path -LiteralPath $configPath -PathType Leaf)) {
    throw "Center appsettings.json does not exist: $configPath"
}
$config = Get-Content -LiteralPath $configPath -Raw | ConvertFrom-Json
if (-not $config.Monitoring) {
    throw 'Center appsettings.json does not contain a Monitoring section'
}
$current = $config.Monitoring.AutoMigrate
$result = [ordered]@{
    status = if ($PlanOnly) { 'PLAN_READY' } else { 'PENDING' }
    node = $NodeName
    siteName = $siteName
    poolName = $poolName
    configPath = $configPath
    currentAutoMigrate = $current
    backupPath = $null
}

if ($PlanOnly) {
    $result | ConvertTo-Json
    exit 0
}
if ($current -eq $false) {
    $result.status = 'PASS_ALREADY_DISABLED'
    $result | ConvertTo-Json
    exit 0
}

New-Item -ItemType Directory -Path $BackupRoot -Force | Out-Null
$backupName = 'appsettings-' + (Get-Date).ToString('yyyyMMdd-HHmmss') + '.json'
$backupPath = Join-Path $BackupRoot $backupName
Copy-Item -LiteralPath $configPath -Destination $backupPath
$result.backupPath = $backupPath

try {
    $config.Monitoring | Add-Member -NotePropertyName AutoMigrate -NotePropertyValue $false -Force
    $json = $config | ConvertTo-Json -Depth 40
    [IO.File]::WriteAllText($configPath, $json, (New-Object Text.UTF8Encoding($false)))
    $verified = Get-Content -LiteralPath $configPath -Raw | ConvertFrom-Json
    if ($verified.Monitoring.AutoMigrate -ne $false) {
        throw 'AutoMigrate verification failed after writing appsettings.json'
    }
    Restart-WebAppPool -Name $poolName
    $result.status = 'PASS'
    $result | ConvertTo-Json
    exit 0
} catch {
    Copy-Item -LiteralPath $backupPath -Destination $configPath -Force
    try { Restart-WebAppPool -Name $poolName } catch { }
    throw
}
