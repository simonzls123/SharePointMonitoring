<#
.SYNOPSIS
Run the DMS HTTP load smoke under the SharePoint server's domain identity.

.DESCRIPTION
This wrapper is intended to be delivered by tools\Run-OnSharePoint.ps1.
It starts a transcript so the caller can read the result over SMB even when
the remote scheduled task has no interactive console.
#>
[CmdletBinding()]
param(
    [string]$TargetUrl = 'http://192.0.2.4/',
    [string]$ApiBase = 'http://192.0.2.3:5000',
    [int]$Concurrency = 10,
    [int]$DurationSeconds = 20,
    [string]$PathList = '',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\run-dms-loadtest-remote.log'
)

$ErrorActionPreference = 'Stop'
$transcriptStarted = $false
try {
    Start-Transcript -Path $LogPath -Force | Out-Null
    $transcriptStarted = $true
    $args = @{
        TargetUrl = $TargetUrl
        ApiBase = $ApiBase
        TargetConcurrentUsers = 5000
        PercentOfTarget = 1
        Concurrency = $Concurrency
        DurationSeconds = $DurationSeconds
        RunName = ("DMS remote concurrency{0} {1}" -f $Concurrency, (Get-Date -Format 'yyyy-MM-dd HH:mm'))
    }
    if (-not [string]::IsNullOrWhiteSpace($PathList)) {
        $args.Paths = @($PathList -split '[,;]' | ForEach-Object { $_.Trim() } | Where-Object { $_ })
    }
    & (Join-Path $PSScriptRoot 'Run-DmsLoadTest.ps1') @args
    'done'
}
catch {
    "ERROR: $($_.Exception.Message)"
    'done'
    throw
}
finally {
    if ($transcriptStarted) { Stop-Transcript | Out-Null }
}
