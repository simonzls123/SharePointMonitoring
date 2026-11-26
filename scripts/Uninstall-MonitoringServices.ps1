<#
.Uninstall-MonitoringServices.ps1 - safe uninstall (total PRD v2 16.5).
Default behavior is NON-destructive: stops and deletes the Windows service only.
Config, spool, quarantine and ProgramData are preserved unless -Purge is given.
SQL principals/logins are NOT touched - use Revoke-MonitoringSqlRights.ps1 explicitly (DBA-run).
Usage:
  .\Uninstall-MonitoringServices.ps1 -ServiceName SharePointMonitoring.Agent
  .\Uninstall-MonitoringServices.ps1 -ServiceName SharePointMonitoring.Agent -Purge
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$ServiceName,
    [switch]$Purge
)

$ErrorActionPreference = "Stop"

$existing = sc.exe query $ServiceName 2>$null
if ($LASTEXITCODE -ne 0) {
    Write-Host "Service $ServiceName does not exist; nothing to uninstall."
    exit 0
}

Write-Host "Stopping service $ServiceName ..."
sc.exe stop $ServiceName | Out-Null
Start-Sleep -Seconds 3
Write-Host "Deleting service $ServiceName ..."
sc.exe delete $ServiceName | Out-Null
Start-Sleep -Seconds 2
Write-Host "Service $ServiceName deleted."

if ($Purge) {
    Write-Host "WARNING: -Purge removes the install directory and ProgramData data (spool/quarantine/cursors)."
    $confirm = Read-Host "Type DELETE to confirm data purge"
    if ($confirm -ne "DELETE") { Write-Host "Purge aborted. Service is already removed."; exit 0 }
    foreach ($path in @(
        "C:\SharePointMonitoring\$($ServiceName -replace 'SharePointMonitoring\.','')",
        "$env:ProgramData\SharePointMonitoring\$($ServiceName -replace 'SharePointMonitoring\.','')"
    )) {
        if (Test-Path $path) {
            Remove-Item -Path $path -Recurse -Force
            Write-Host "Removed $path"
        }
    }
    Write-Host "Data purged. SQL principals were NOT touched (see Revoke-MonitoringSqlRights.ps1)."
} else {
    Write-Host "Done. Config/spool/data preserved. To purge later re-run with -Purge."
    Write-Host "SQL principals were NOT touched (see Revoke-MonitoringSqlRights.ps1)."
}
