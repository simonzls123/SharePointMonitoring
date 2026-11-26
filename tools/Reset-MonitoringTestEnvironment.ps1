<#
.SYNOPSIS
Removes the monitoring deployment from one test server while preserving a
recoverable backup.

.DESCRIPTION
This script stops and deletes only SharePointMonitoring role services,
optionally removes the Center IIS site and its dedicated application pool,
unregisters the AccessCollector task, and moves monitoring runtime/configuration
paths into BackupRoot. It never removes SharePoint business IIS sites or
databases.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$BackupRoot,
    [string]$CenterSiteName = 'SharePointMonitoring',
    [string]$CenterPoolName = 'MonitoringCenterPool',
    [string]$FarmTaskName = 'AccessCollector',
    [string]$LogPath = 'C:\ProgramData\SharePointMonitoringFreshProof\reset-monitoring.log',
    [switch]$RemoveCenterSite,
    [switch]$ConfirmReset
)

$ErrorActionPreference = 'Stop'

if (-not $ConfirmReset) {
    throw 'Pass -ConfirmReset after reviewing the inventory'
}
$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Reset requires an elevated Administrator PowerShell session'
}

$computer = [Environment]::MachineName
New-Item -ItemType Directory -Path (Split-Path -Parent $LogPath) -Force | Out-Null
Set-Content -LiteralPath $LogPath -Value ("# reset start computer=$computer utc=$([DateTime]::UtcNow.ToString('o'))") -Encoding UTF8
$backup = Join-Path $BackupRoot ((Get-Date).ToString('yyyyMMdd-HHmmss') + "-$computer")
New-Item -ItemType Directory -Path $backup -Force | Out-Null
$backupAcl = New-Object Security.AccessControl.DirectorySecurity
$backupAcl.SetAccessRuleProtection($true, $false)
foreach ($sid in @(
    [Security.Principal.WindowsIdentity]::GetCurrent().User,
    (New-Object Security.Principal.SecurityIdentifier('S-1-5-18')),
    (New-Object Security.Principal.SecurityIdentifier('S-1-5-32-544'))
)) {
    $backupAcl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule(
        $sid, 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow')))
}
Set-Acl -LiteralPath $backup -AclObject $backupAcl
$fileBackup = Join-Path $backup 'files'
New-Item -ItemType Directory -Path $fileBackup -Force | Out-Null

function Write-Step([string]$Message) {
    $line = '{0} {1}' -f ([DateTime]::UtcNow.ToString('o')), $Message
    $line | Tee-Object -FilePath (Join-Path $backup 'reset.log') -Append
    $line | Add-Content -LiteralPath $LogPath -Encoding UTF8
}

function Test-MonitoringSourcePath([string]$Path) {
    $full = [IO.Path]::GetFullPath($Path).TrimEnd('\')
    $allowed = @(
        'C:\SharePointMonitoring',
        'C:\ProgramData\SharePointMonitoring',
        'C:\ProgramData\AccessCollector'
    )
    foreach ($root in $allowed) {
        if ($full.Equals($root, [StringComparison]::OrdinalIgnoreCase) -or
            $full.StartsWith($root + '\', [StringComparison]::OrdinalIgnoreCase)) {
            return $full
        }
    }
    throw "Refusing to move a path outside the monitoring data roots: $Path"
}

function Move-MonitoringPath([string]$Path) {
    if (-not (Test-Path -LiteralPath $Path)) { return }
    $source = Test-MonitoringSourcePath $Path
    $relative = $source.Substring(3).Replace('\', '__')
    $destination = Join-Path $fileBackup $relative
    if (Test-Path -LiteralPath $destination) {
        throw "Backup destination already exists: $destination"
    }
    try {
        Move-Item -LiteralPath $source -Destination $destination
        Write-Step "moved=$source backup=$destination"
    } catch {
        Write-Step "move-warning source=$source error=$($_.Exception.Message)"
    }
}

trap {
    try { Write-Step ("reset-failed: " + ($_ | Out-String)) } catch {}
    exit 1
}

$services = @('SharePointMonitoring.Worker', 'SharePointMonitoring.Agent', 'SharePointMonitoring.SqlCollector')
$scope = [ordered]@{
    computer = $computer
    collectedUtc = [DateTime]::UtcNow.ToString('o')
    backupRoot = $backup
    services = @()
    farmTask = $null
    centerSite = $null
    centerPool = $null
}

foreach ($serviceName in $services) {
    $service = Get-CimInstance Win32_Service -Filter "Name='$serviceName'" -ErrorAction SilentlyContinue
    if (-not $service) { continue }
    $scope.services += [pscustomobject]@{
        name = $service.Name
        state = $service.State
        startName = $service.StartName
        pathName = $service.PathName
    }
}

$task = Get-ScheduledTask -TaskName $FarmTaskName -TaskPath '\' -ErrorAction SilentlyContinue
if ($task) {
    $scope.farmTask = [pscustomobject]@{
        taskName = $task.TaskName
        state = [string]$task.State
        actionCount = @($task.Actions).Count
    }
    Export-ScheduledTask -TaskName $FarmTaskName -TaskPath '\' |
        Set-Content -LiteralPath (Join-Path $backup 'AccessCollector.xml') -Encoding UTF8
}

if (Get-Module -ListAvailable -Name WebAdministration) {
    Import-Module WebAdministration
    $site = Get-Website -Name $CenterSiteName -ErrorAction SilentlyContinue
    if ($site) {
        $scope.centerSite = [pscustomobject]@{
            name = $site.Name
            state = [string]$site.State
            physicalPath = [string]$site.PhysicalPath
            applicationPool = [string]$site.ApplicationPool
            bindings = @($site.Bindings.Collection | ForEach-Object { $_.BindingInformation })
        }
        & "$env:WINDIR\System32\inetsrv\appcmd.exe" list site $CenterSiteName /config /xml |
            Set-Content -LiteralPath (Join-Path $backup 'center-site.xml') -Encoding UTF8
    }
    if (Get-Item "IIS:\AppPools\$CenterPoolName" -ErrorAction SilentlyContinue) {
        $scope.centerPool = [pscustomobject]@{
            name = $CenterPoolName
            state = (Get-WebAppPoolState -Name $CenterPoolName).Value
        }
    }
}

$iisConfig = Join-Path $env:WINDIR 'System32\inetsrv\config\applicationHost.config'
if (Test-Path -LiteralPath $iisConfig) {
    Copy-Item -LiteralPath $iisConfig -Destination (Join-Path $backup 'applicationHost.config')
}
$scope | ConvertTo-Json -Depth 8 |
    Set-Content -LiteralPath (Join-Path $backup 'pre-reset-state.json') -Encoding UTF8

if ($RemoveCenterSite -and (Get-Module -ListAvailable -Name WebAdministration)) {
    Import-Module WebAdministration
    if (Get-Website -Name $CenterSiteName -ErrorAction SilentlyContinue) {
        Stop-Website -Name $CenterSiteName -ErrorAction SilentlyContinue
        Remove-Website -Name $CenterSiteName
        Write-Step "removed-iis-site=$CenterSiteName"
    }
    if (Get-Item "IIS:\AppPools\$CenterPoolName" -ErrorAction SilentlyContinue) {
        if ((Get-WebAppPoolState -Name $CenterPoolName).Value -ne 'Stopped') {
            Stop-WebAppPool -Name $CenterPoolName
        }
        Remove-WebAppPool -Name $CenterPoolName
        Write-Step "removed-iis-pool=$CenterPoolName"
    }
}

if ($task) {
    Stop-ScheduledTask -TaskName $FarmTaskName -TaskPath '\' -ErrorAction SilentlyContinue
    Unregister-ScheduledTask -TaskName $FarmTaskName -TaskPath '\' -Confirm:$false
    Write-Step "removed-scheduled-task=$FarmTaskName"
}

foreach ($serviceName in $services) {
    $service = Get-Service -Name $serviceName -ErrorAction SilentlyContinue
    if (-not $service) { continue }
    if ($service.Status -ne 'Stopped') {
        Stop-Service -Name $serviceName -Force
        $service.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(30))
    }
    & sc.exe delete $serviceName | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Failed to delete service $serviceName" }
    Write-Step "removed-service=$serviceName"
}

$orphans = @(Get-CimInstance Win32_Process | Where-Object {
    $_.ExecutablePath -and $_.ExecutablePath.StartsWith('C:\SharePointMonitoring\releases\', [StringComparison]::OrdinalIgnoreCase)
})
foreach ($process in $orphans) {
    Stop-Process -Id $process.ProcessId -Force -ErrorAction Stop
    Write-Step "stopped-orphan-process=$($process.ProcessId) path=$($process.ExecutablePath)"
}

$paths = @(
    'C:\SharePointMonitoring\Api',
    'C:\SharePointMonitoring\Worker',
    'C:\SharePointMonitoring\Agent',
    'C:\SharePointMonitoring\SqlCollector',
    'C:\SharePointMonitoring\AccessCollector',
    'C:\SharePointMonitoring\releases',
    'C:\SharePointMonitoring\release',
    'C:\SharePointMonitoring\packages',
    'C:\SharePointMonitoring\deployment-runs',
    'C:\SharePointMonitoring\incoming',
    'C:\SharePointMonitoring\environment.json',
    'C:\SharePointMonitoring\environment.input.json',
    'C:\SharePointMonitoring\deployment-secrets.json',
    'C:\ProgramData\SharePointMonitoring',
    'C:\ProgramData\AccessCollector'
)
foreach ($path in $paths) {
    Move-MonitoringPath $path
}

$remainingServices = @(Get-Service -Name 'SharePointMonitoring.*' -ErrorAction SilentlyContinue |
    Where-Object { $_.Name -in $services })
$remainingTask = Get-ScheduledTask -TaskName $FarmTaskName -TaskPath '\' -ErrorAction SilentlyContinue
$remainingSite = if (Get-Module -ListAvailable -Name WebAdministration) { Get-Website -Name $CenterSiteName -ErrorAction SilentlyContinue } else { $null }
$result = [ordered]@{
    status = if ($remainingServices.Count -eq 0 -and -not $remainingTask -and
        (-not $RemoveCenterSite -or -not $remainingSite)) { 'PASS' } else { 'FAIL' }
    computer = $computer
    backup = $backup
    remainingServices = @($remainingServices | Select-Object Name,Status)
    remainingFarmTask = [bool]$remainingTask
    remainingCenterSite = [bool]$remainingSite
}
$result | ConvertTo-Json -Depth 6 |
    Set-Content -LiteralPath (Join-Path $backup 'reset-result.json') -Encoding UTF8
$result | ConvertTo-Json -Depth 6
Write-Step 'reset-done'
if ($result.status -ne 'PASS') { exit 1 }
