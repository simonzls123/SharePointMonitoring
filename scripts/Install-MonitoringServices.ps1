<#
.SYNOPSIS
    Registers or updates SharePointMonitoring components as Windows services.
.DESCRIPTION
    Target executables must reference Microsoft.Extensions.Hosting.WindowsServices
    and call AddWindowsService. This script only manages SCM registration, recovery,
    and startup verification; sc.exe cannot convert a console process into a service.
.PARAMETER InstallDir
    Parent directory containing the published component subdirectories.
.PARAMETER Components
    Services to install: Api / Worker / Agent / SqlCollector / All.
.PARAMETER StartTimeoutSeconds
    Maximum time to wait for Running status. Default: 60 seconds.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$InstallDir,
    [ValidateSet("Api", "Worker", "Agent", "SqlCollector", "All")]
    [string[]]$Components = @("All"),
    [ValidateRange(10, 600)][int]$StartTimeoutSeconds = 60
)

$ErrorActionPreference = "Stop"

$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = New-Object Security.Principal.WindowsPrincipal($identity)
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw "Run this script from an elevated PowerShell session."
}

$resolvedInstallDir = (Resolve-Path -LiteralPath $InstallDir).Path
$scExe = Join-Path $env:SystemRoot "System32\sc.exe"

$services = [ordered]@{
    "Api"          = @{ Name = "SharePointMonitoring.Api";          Exe = "Monitoring.Api\Monitoring.Api.exe";                   DisplayName = "SharePoint Monitoring API" }
    "Worker"       = @{ Name = "SharePointMonitoring.Worker";       Exe = "Monitoring.Worker\Monitoring.Worker.exe";             DisplayName = "SharePoint Monitoring Worker" }
    "Agent"        = @{ Name = "SharePointMonitoring.Agent";        Exe = "Monitoring.Agent\Monitoring.Agent.exe";               DisplayName = "SharePoint Monitoring Agent (WFE/App)" }
    "SqlCollector" = @{ Name = "SharePointMonitoring.SqlCollector"; Exe = "Monitoring.SqlCollector\Monitoring.SqlCollector.exe"; DisplayName = "SharePoint Monitoring SQL Collector" }
}

function Invoke-Sc {
    param([Parameter(Mandatory = $true)][string[]]$Arguments)
    $output = & $scExe @Arguments 2>&1
    if ($LASTEXITCODE -ne 0) {
        throw "sc.exe $($Arguments -join ' ') failed (ExitCode=$LASTEXITCODE): $($output -join [Environment]::NewLine)"
    }
    return $output
}

function Stop-ServiceAndWait {
    param([Parameter(Mandatory = $true)][string]$Name)
    $service = Get-Service -Name $Name -ErrorAction SilentlyContinue
    if ($null -eq $service -or $service.Status -eq "Stopped") { return }
    Stop-Service -Name $Name
    $service.WaitForStatus(
        [System.ServiceProcess.ServiceControllerStatus]::Stopped,
        [TimeSpan]::FromSeconds($StartTimeoutSeconds))
}

function Show-RecentServiceErrors {
    param([Parameter(Mandatory = $true)][string]$Name)
    Write-Warning "Service $Name failed to start. Recent related events:"
    try {
        Get-WinEvent -FilterHashtable @{
            LogName = @("Application", "System")
            StartTime = (Get-Date).AddMinutes(-10)
            Level = 1, 2, 3
        } -ErrorAction Stop |
            Where-Object {
                $_.Message -like "*$Name*" -or
                $_.ProviderName -in @("Service Control Manager", ".NET Runtime", "Application Error")
            } |
            Select-Object -First 20 TimeCreated, LogName, ProviderName, Id, LevelDisplayName, Message |
            Format-List | Out-Host
    }
    catch { Write-Warning "Unable to read event logs: $($_.Exception.Message)" }
}

$selected = if ($Components -contains "All") { @($services.Keys) } else { @($Components) }

foreach ($key in $selected) {
    $svc = $services[$key]
    $exePath = Join-Path $resolvedInstallDir $svc.Exe
    if (-not (Test-Path -LiteralPath $exePath -PathType Leaf)) {
        throw "Service executable not found: $exePath"
    }
    $exePath = (Resolve-Path -LiteralPath $exePath).Path
    $quotedBinaryPath = '"' + $exePath + '"'

    Write-Host "Configuring $($svc.Name) -> $quotedBinaryPath"
    $existing = Get-Service -Name $svc.Name -ErrorAction SilentlyContinue
    if ($existing) {
        Stop-ServiceAndWait -Name $svc.Name
        Invoke-Sc -Arguments @(
            "config", $svc.Name,
            "binPath=", $quotedBinaryPath,
            "start=", "delayed-auto",
            "DisplayName=", $svc.DisplayName) | Out-Null
    }
    else {
        Invoke-Sc -Arguments @(
            "create", $svc.Name,
            "binPath=", $quotedBinaryPath,
            "start=", "delayed-auto",
            "DisplayName=", $svc.DisplayName) | Out-Null
    }

    Invoke-Sc -Arguments @(
        "description", $svc.Name,
        "SharePoint 2019 monitoring service: $($svc.DisplayName)") | Out-Null
    Invoke-Sc -Arguments @(
        "failure", $svc.Name,
        "reset=", "86400",
        "actions=", "restart/60000/restart/60000/restart/60000") | Out-Null
    Invoke-Sc -Arguments @("failureflag", $svc.Name, "1") | Out-Null

    try {
        Start-Service -Name $svc.Name
        $running = Get-Service -Name $svc.Name
        $running.WaitForStatus(
            [System.ServiceProcess.ServiceControllerStatus]::Running,
            [TimeSpan]::FromSeconds($StartTimeoutSeconds))
        $running.Refresh()
        if ($running.Status -ne "Running") {
            throw "Final service status is $($running.Status)."
        }
        Write-Host "$($svc.Name) is Running."
    }
    catch {
        Show-RecentServiceErrors -Name $svc.Name
        throw
    }
}

Write-Host "Completed. All selected services reached Running status."
