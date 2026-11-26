<#
.SYNOPSIS
One-command deploy, verify, or rollback for every monitoring role assigned to this node.

.DESCRIPTION
One command reads the environment topology, discovers the local node and existing
configuration, validates every assigned role before making changes, then applies
the roles in a fixed safe order. Failed batch deployments roll back roles that
were successfully upgraded earlier in the same run.

.EXAMPLE
.\Deploy-MonitoringNode.ps1 -EnvironmentPath C:\SharePointMonitoring\environment.json -PlanOnly

.EXAMPLE
.\Deploy-MonitoringNode.ps1 -EnvironmentPath C:\SharePointMonitoring\environment.json

.EXAMPLE
.\Deploy-MonitoringNode.ps1 -EnvironmentPath C:\SharePointMonitoring\environment.json -Action Verify

.EXAMPLE
.\Deploy-MonitoringNode.ps1 -EnvironmentPath C:\SharePointMonitoring\environment.json -Action Rollback
#>
[CmdletBinding()]
param(
    [ValidateSet('Deploy', 'Verify', 'Rollback')]
    [string]$Action = 'Deploy',
    [string]$EnvironmentPath,
    [string]$SecretsPath = 'C:\SharePointMonitoring\deployment-secrets.json',
    [string]$ReleaseRoot,
    [string]$NodeName = $env:COMPUTERNAME,
    [string]$InstallRoot = 'C:\SharePointMonitoring',
    [string]$ReportRoot,
    [string[]]$Roles,
    [switch]$PlanOnly,
    [switch]$RequireHealthyCenter,
    [int]$VerifyTimeoutSeconds = 240
)

$ErrorActionPreference = 'Stop'
$script:roleOrder = @('Center', 'Worker', 'WfeAgent', 'SqlCollector', 'FarmInventory')
$script:runReport = $null
$script:runRoot = $null
$script:summaryPath = $null

function New-RunId {
    return (Get-Date).ToString('yyyyMMdd-HHmmss') + '-' + [guid]::NewGuid().ToString('N').Substring(0, 8)
}

function Write-RunReport([string]$Status, [string]$ErrorText) {
    if (-not $script:summaryPath) { return }
    $value = [ordered]@{
        status = $Status
        action = $Action
        planOnly = [bool]$PlanOnly
        node = $script:runReport.node
        releaseVersion = $script:runReport.releaseVersion
        startedUtc = $script:runReport.startedUtc
        completedUtc = [DateTime]::UtcNow.ToString('o')
        summary = $script:runReport.summary
        error = $ErrorText
        roles = @($script:runReport.roles)
        rollbackResults = @($script:runReport.rollbackResults)
    }
    $directory = Split-Path -Parent $script:summaryPath
    New-Item -ItemType Directory -Path $directory -Force | Out-Null
    $value | ConvertTo-Json -Depth 20 |
        Set-Content -LiteralPath $script:summaryPath -Encoding UTF8
    Write-Host ("deployment-report {0}: {1}" -f $Status, $script:summaryPath)
}

function Resolve-ExistingFile([string]$Path, [string]$Description) {
    if ([string]::IsNullOrWhiteSpace($Path)) { return $null }
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) {
        throw "$Description does not exist: $Path"
    }
    return (Resolve-Path -LiteralPath $Path).ProviderPath
}

function Resolve-FileSystemDirectory([string]$Path, [string]$Description) {
    if (-not (Test-Path -LiteralPath $Path -PathType Container)) {
        throw "$Description does not exist: $Path"
    }
    $resolved = Resolve-Path -LiteralPath $Path
    if ($resolved.Provider.Name -ne 'FileSystem') {
        throw "$Description must use a filesystem path: $Path"
    }
    return $resolved.ProviderPath.TrimEnd('\', '/')
}

function Resolve-EnvironmentFile {
    if ($EnvironmentPath) {
        return Resolve-ExistingFile $EnvironmentPath 'environment file'
    }
    $candidates = @(
        (Join-Path $InstallRoot 'environment.json'),
        (Join-Path $env:ProgramData 'SharePointMonitoring\environment.json'),
        (Join-Path (Get-Location).Path 'environment.json')
    )
    if ($ReleaseRoot) { $candidates += Join-Path $ReleaseRoot 'environment.json' }
    foreach ($candidate in $candidates) {
        if (Test-Path -LiteralPath $candidate -PathType Leaf) {
            return (Resolve-Path -LiteralPath $candidate).ProviderPath
        }
    }
    throw 'Environment file not found. Pass -EnvironmentPath.'
}

function Resolve-ReleaseRoot {
    if ($ReleaseRoot) {
        $root = Resolve-FileSystemDirectory $ReleaseRoot 'release root'
        if (-not (Test-Path -LiteralPath (Join-Path $root 'release.json') -PathType Leaf)) {
            throw 'Release root must contain release.json'
        }
        return $root
    }
    $candidates = @($PSScriptRoot, (Split-Path -Parent $PSScriptRoot))
    foreach ($candidate in $candidates) {
        if ($candidate -and (Test-Path -LiteralPath (Join-Path $candidate 'release.json') -PathType Leaf)) {
            return (Resolve-Path -LiteralPath $candidate).ProviderPath
        }
    }
    return $null
}

function Resolve-ToolRoot([string]$ResolvedReleaseRoot) {
    $candidates = @()
    if ($ResolvedReleaseRoot) { $candidates += (Join-Path $ResolvedReleaseRoot 'tools') }
    $candidates += $PSScriptRoot
    if (Test-Path -LiteralPath (Join-Path $PSScriptRoot 'tools') -PathType Container) {
        $candidates += (Join-Path $PSScriptRoot 'tools')
    }
    foreach ($candidate in $candidates) {
        if (Test-Path -LiteralPath (Join-Path $candidate 'Install-MonitoringRole.ps1') -PathType Leaf) {
            return (Resolve-Path -LiteralPath $candidate).ProviderPath
        }
    }
    throw 'Install-MonitoringRole.ps1 was not found beside this script or in the release tools directory'
}

function Get-SelectedNode($Topology) {
    $matches = @($Topology.nodes | Where-Object {
        $_.name -ieq $NodeName -or $_.address -ieq $NodeName
    })
    if ($matches.Count -ne 1) {
        throw "Environment must contain exactly one node named or addressed as '$NodeName'; found $($matches.Count)"
    }
    return $matches[0]
}

function Get-SelectedRoles($Node) {
    $assigned = @($Node.roles)
    if ($Roles -and @($Roles).Count -gt 0) {
        foreach ($role in @($Roles)) {
            if ($script:roleOrder -notcontains $role) { throw "Unknown role: $role" }
            if ($assigned -notcontains $role) { throw "Node is not assigned role $role" }
        }
    }
    $selected = @($script:roleOrder | Where-Object {
        $assigned -contains $_
    })
    if ($Roles -and @($Roles).Count -gt 0) {
        $requested = @($Roles)
        $selected = @($script:roleOrder | Where-Object { $requested -contains $_ })
    }
    if ($selected.Count -eq 0) { throw 'No monitoring roles are assigned to this node' }
    return $selected
}

function Get-ConfigurationInDirectory([string]$Directory, [string]$Description) {
    if (-not $Directory) { return $null }
    $config = Join-Path $Directory 'appsettings.json'
    if (-not (Test-Path -LiteralPath $config -PathType Leaf)) {
        throw "$Description exists but appsettings.json is missing: $config"
    }
    return [pscustomobject]@{
        directory = $Directory.TrimEnd('\', '/')
        config = (Resolve-Path -LiteralPath $config).ProviderPath
    }
}

function Get-CurrentRoleInstall($Role, $Topology, $Node) {
    if ($Role -eq 'Center') {
        $siteName = if ($Topology.centerIis.siteName) { $Topology.centerIis.siteName } else { 'SharePointMonitoring' }
        $physicalPath = $null
        if (Get-Module -ListAvailable -Name WebAdministration) {
            Import-Module WebAdministration -ErrorAction Stop
            $site = Get-Website -Name $siteName -ErrorAction SilentlyContinue
            if ($site) { $physicalPath = [string]$site.PhysicalPath }
        }
        if (-not $physicalPath) {
            # The plan can still inspect an existing IIS installation when the
            # WebAdministration module is unavailable to the current process.
            $iisConfig = Join-Path $env:WINDIR 'System32\inetsrv\config\applicationHost.config'
            if (Test-Path -LiteralPath $iisConfig -PathType Leaf) {
                [xml]$xml = Get-Content -LiteralPath $iisConfig -Raw
                $siteXml = @($xml.configuration.'system.applicationHost'.sites.site |
                    Where-Object { $_.name -eq $siteName }) | Select-Object -First 1
                if ($siteXml) {
                    $virtual = @($siteXml.application | Where-Object path -eq '/' |
                        ForEach-Object { $_.virtualDirectory } |
                        Where-Object path -eq '/') | Select-Object -First 1
                    if ($virtual) { $physicalPath = [string]$virtual.physicalPath }
                }
            }
        }
        if (-not $physicalPath) {
            return [pscustomobject]@{ installed = $false; directory = $null; config = $null; detail = "IIS site '$siteName' is not installed" }
        }
        $directory = [Environment]::ExpandEnvironmentVariables($physicalPath)
        $found = Get-ConfigurationInDirectory $directory "Center IIS site '$siteName'"
        return [pscustomobject]@{ installed = $true; directory = $found.directory; config = $found.config; detail = $directory }
    }

    if ($Role -eq 'FarmInventory') {
        $taskName = if ($Topology.farmTaskName) { $Topology.farmTaskName } else { 'AccessCollector' }
        $task = Get-ScheduledTask -TaskName $taskName -TaskPath '\' -ErrorAction SilentlyContinue
        if (-not $task) {
            return [pscustomobject]@{ installed = $false; directory = $null; config = $null; detail = "scheduled task '$taskName' is not installed" }
        }
        $actions = @($task.Actions)
        if ($actions.Count -ne 1) { throw "Scheduled task '$taskName' must have exactly one action" }
        $directory = if ($actions[0].WorkingDirectory) {
            [Environment]::ExpandEnvironmentVariables([string]$actions[0].WorkingDirectory)
        } else {
            Split-Path -Parent ([Environment]::ExpandEnvironmentVariables([string]$actions[0].Execute))
        }
        $config = Join-Path $directory 'accesscollector.config.json'
        if (-not (Test-Path -LiteralPath $config -PathType Leaf)) {
            throw "Farm installation exists but accesscollector.config.json is missing: $config"
        }
        return [pscustomobject]@{
            installed = $true
            directory = $directory.TrimEnd('\', '/')
            config = (Resolve-Path -LiteralPath $config).ProviderPath
            detail = $directory
        }
    }

    $serviceNames = @{
        Worker = 'SharePointMonitoring.Worker'
        WfeAgent = 'SharePointMonitoring.Agent'
        SqlCollector = 'SharePointMonitoring.SqlCollector'
    }
    $serviceName = $serviceNames[$Role]
    $service = Get-CimInstance Win32_Service -Filter "Name='$serviceName'" -ErrorAction SilentlyContinue
    if (-not $service) {
        return [pscustomobject]@{ installed = $false; directory = $null; config = $null; detail = "service '$serviceName' is not installed" }
    }
    $directory = Get-MonitoringServiceConfigurationDirectory $service.PathName
    $found = Get-ConfigurationInDirectory $directory "Service '$serviceName'"
    return [pscustomobject]@{ installed = $true; directory = $found.directory; config = $found.config; detail = $service.PathName }
}

function Test-PathEqual([string]$Left, [string]$Right) {
    if (-not $Left -or -not $Right) { return $false }
    $a = [IO.Path]::GetFullPath($Left).TrimEnd('\', '/')
    $b = [IO.Path]::GetFullPath($Right).TrimEnd('\', '/')
    return [string]::Equals($a, $b, [StringComparison]::OrdinalIgnoreCase)
}

function Invoke-ToolScript([string]$ScriptPath, [string[]]$Arguments, [string]$LogPath) {
    $powerShellPath = (Get-Process -Id $PID).Path
    if (-not $powerShellPath) {
        $powerShellPath = Join-Path $PSHOME 'powershell.exe'
    }
    $output = @(& $powerShellPath -NoLogo -NoProfile -ExecutionPolicy Bypass -File $ScriptPath @Arguments 2>&1)
    $exitCode = $LASTEXITCODE
    if ($LogPath) {
        New-Item -ItemType Directory -Path (Split-Path -Parent $LogPath) -Force | Out-Null
        $output | ForEach-Object { [string]$_ } | Set-Content -LiteralPath $LogPath -Encoding UTF8
    }
    $output | ForEach-Object { Write-Host ([string]$_) }
    return $exitCode
}

function New-RoleConfiguration([string]$Role, [string]$ConfigPath, [string]$BaseConfigPath) {
    $builder = Join-Path $script:toolRoot 'New-MonitoringConfiguration.ps1'
    $arguments = @{
        TopologyPath = $script:environmentFull
        Role = $Role
        NodeName = $NodeName
        OutputPath = $ConfigPath
        SecretsPath = $SecretsPath
        Force = $true
    }
    if ($BaseConfigPath) { $arguments.BaseConfigPath = $BaseConfigPath }
    & $builder @arguments
}

function Invoke-RoleTool(
    [string]$Role,
    [ValidateSet('Preflight', 'Install', 'Upgrade', 'Rollback', 'Verify')]
    [string]$RoleAction,
    [string]$ConfigPath,
    [switch]$ReuseExistingRelease
) {
    $installer = Join-Path $script:toolRoot 'Install-MonitoringRole.ps1'
    $report = Join-Path $script:runRoot ("reports\{0}-{1}.json" -f $Role, $RoleAction.ToLowerInvariant())
    $log = Join-Path $script:runRoot ("logs\{0}-{1}.log" -f $Role, $RoleAction.ToLowerInvariant())
    $arguments = @(
        '-Action', $RoleAction,
        '-Role', $Role,
        '-TopologyPath', $script:environmentFull,
        '-NodeName', $NodeName,
        '-InstallRoot', $InstallRoot,
        '-SecretsPath', $SecretsPath,
        '-ReportPath', $report,
        '-VerifyTimeoutSeconds', [string]$VerifyTimeoutSeconds
    )
    if ($script:releaseRoot) {
        $arguments += @('-ReleaseRoot', $script:releaseRoot)
    }
    if ($ConfigPath) {
        $arguments += @('-ConfigPath', $ConfigPath)
    }
    if ($ReuseExistingRelease) {
        $arguments += '-ReuseExistingRelease'
    }
    $exitCode = Invoke-ToolScript $installer $arguments $log
    if ($exitCode -ne 0) {
        throw "$RoleAction failed for $Role; report=$report log=$log"
    }
    return [pscustomobject]@{ role = $Role; action = $RoleAction; report = $report; log = $log }
}

function Get-LocalNodeSafetyCheck($Node) {
    $machineName = [Environment]::MachineName
    if ($machineName -ieq $Node.name) { return $true }
    if ($machineName -ieq $Node.address) { return $true }
    return $false
}

function Get-CenterHealth {
    $health = Invoke-RestMethod -Uri "$($script:topology.centerBaseUrl.TrimEnd('/'))/api/health/full" `
        -TimeoutSec 30
    if ($RequireHealthyCenter -and $health.status -ne 'HEALTHY') {
        throw "Center health is $($health.status): $($health.reason)"
    }
    return $health
}

function Invoke-BatchRollback($CompletedRoles) {
    $results = New-Object System.Collections.Generic.List[object]
    $items = @($CompletedRoles | ForEach-Object { $_ })
    for ($index = $items.Count - 1; $index -ge 0; $index--) {
        $entry = $items[$index]
        if ($entry.action -notin @('Upgrade', 'Reuse')) { continue }
        try {
            $result = Invoke-RoleTool $entry.role 'Rollback' $null
            $results.Add([pscustomobject]@{ role = $entry.role; status = 'PASS'; report = $result.report })
        } catch {
            $results.Add([pscustomobject]@{ role = $entry.role; status = 'FAIL'; error = $_.Exception.Message })
        }
    }
    return $results.ToArray()
}

try {
    $InstallRoot = [IO.Path]::GetFullPath($InstallRoot).TrimEnd('\', '/')
    $script:releaseRoot = Resolve-ReleaseRoot
    if ($Action -eq 'Deploy' -and -not $script:releaseRoot) {
        throw 'Deploy requires a release root containing release.json'
    }
    $script:toolRoot = Resolve-ToolRoot $script:releaseRoot
    . (Join-Path $script:toolRoot 'MonitoringRelease.Common.ps1')
    $script:environmentFull = Resolve-EnvironmentFile
    $script:topology = Get-Content -LiteralPath $script:environmentFull -Raw | ConvertFrom-Json
    $node = Get-SelectedNode $script:topology
    $selectedRoles = Get-SelectedRoles $node

    if ($Action -ne 'Rollback' -and -not $PlanOnly -and -not (Get-LocalNodeSafetyCheck $node)) {
        throw "Running on '$([Environment]::MachineName)' but environment node is '$($node.name)'/'$($node.address)'"
    }
    if ($Action -eq 'Deploy' -and -not $PlanOnly) {
        $principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
        if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
            throw 'Deploy and Rollback require an elevated Administrator PowerShell session'
        }
    }

    $runId = New-RunId
    $script:runRoot = if ($ReportRoot) {
        Join-Path ([IO.Path]::GetFullPath($ReportRoot).TrimEnd('\', '/')) $runId
    } else {
        Join-Path $InstallRoot ("deployment-runs\{0}" -f $runId)
    }
    $script:summaryPath = Join-Path $script:runRoot 'summary.json'
    New-Item -ItemType Directory -Path $script:runRoot -Force | Out-Null
    New-Item -ItemType Directory -Path (Join-Path $script:runRoot 'reports') -Force | Out-Null
    New-Item -ItemType Directory -Path (Join-Path $script:runRoot 'logs') -Force | Out-Null

    $releaseVersion = $null
    if ($script:releaseRoot) {
        $releaseVersion = (Get-Content -LiteralPath (Join-Path $script:releaseRoot 'release.json') -Raw |
            ConvertFrom-Json).version
    }
    $script:runReport = [ordered]@{
        node = $node.name
        releaseVersion = $releaseVersion
        startedUtc = [DateTime]::UtcNow.ToString('o')
        summary = $null
        roles = @()
        rollbackResults = @()
    }

    $plan = New-Object System.Collections.Generic.List[object]
    foreach ($role in $selectedRoles) {
        $row = [ordered]@{
            role = $role
            action = $null
            currentDirectory = $null
            baseConfig = $null
            packageDirectory = $null
            targetDirectory = $null
            version = $null
            schemaVersion = $null
            status = 'PLANNED'
            report = $null
            log = $null
            error = $null
        }
        if ($Action -eq 'Deploy') {
            $package = Join-Path $script:releaseRoot $role
            $manifest = Test-MonitoringPackage -PackageDir $package
            $row.packageDirectory = (Resolve-Path -LiteralPath $package).ProviderPath
            $row.version = $manifest.version
            $row.schemaVersion = $manifest.schemaVersion
            $target = Join-Path $InstallRoot ("releases\{0}\{1}" -f $role, $manifest.version)
            $row.targetDirectory = $target
            $current = Get-CurrentRoleInstall $role $script:topology $node
            $row.currentDirectory = $current.directory
            if (-not $current.installed) {
                $row.action = 'Install'
            } elseif (Test-PathEqual $current.directory $target) {
                $row.action = 'Skip'
                $row.baseConfig = $current.config
            } elseif (Test-Path -LiteralPath $target) {
                $null=Test-MonitoringInstalledRelease -PackageDir $package -ReleaseDir $target
                $row.action = 'Reuse'
                $row.baseConfig = $current.config
            } else {
                $row.action = 'Upgrade'
                $row.baseConfig = $current.config
            }
        } else {
            $row.action = $Action
        }
        $plan.Add($row)
    }

    $script:runReport['roles'] = $plan.ToArray()
    $plan.ToArray() | ForEach-Object { [pscustomobject]$_ } |
        Select-Object role, action, currentDirectory, baseConfig, version |
        Format-Table -AutoSize
    if ($PlanOnly) {
        $script:runReport['summary'] = 'Plan validated; no service, IIS, task, database, or file configuration was changed.'
        Write-RunReport 'PLAN_READY' $null
        exit 0
    }

    if ($Action -eq 'Verify') {
        $verified = New-Object System.Collections.Generic.List[object]
        foreach ($row in $plan) {
            $result = Invoke-RoleTool $row.role 'Verify' $null
            $row.status = 'PASS'
            $row.report = $result.report
            $row.log = $result.log
            $verified.Add($result)
        }
        $health = Get-CenterHealth
        $script:runReport['summary'] = "All assigned roles verified; center health=$($health.status), schema=$($health.schema)."
        Write-RunReport 'PASS' $null
        exit 0
    }

    if ($Action -eq 'Rollback') {
        $rollbackResults = New-Object System.Collections.Generic.List[object]
        $errors = New-Object System.Collections.Generic.List[string]
        for ($index = $plan.Count - 1; $index -ge 0; $index--) {
            $row = $plan[$index]
            try {
                $result = Invoke-RoleTool $row.role 'Rollback' $null
                $row.status = 'ROLLED_BACK'
                $row.report = $result.report
                $row.log = $result.log
                $rollbackResults.Add([pscustomobject]@{ role = $row.role; status = 'PASS'; report = $result.report })
            } catch {
                $row.status = 'FAIL'
                $row.error = $_.Exception.Message
                $rollbackResults.Add([pscustomobject]@{ role = $row.role; status = 'FAIL'; error = $_.Exception.Message })
                $errors.Add($_.Exception.Message)
            }
        }
        $script:runReport['roles'] = $plan.ToArray()
        $script:runReport['rollbackResults'] = $rollbackResults.ToArray()
        if ($errors.Count -gt 0) {
            $script:runReport['summary'] = 'One or more assigned roles could not be rolled back.'
            Write-RunReport 'FAIL' ($errors -join '; ')
            throw 'Rollback did not complete for every assigned role'
        }
        $health = Get-CenterHealth
        $script:runReport['summary'] = "All assigned roles rolled back and fresh data verified; center health=$($health.status)."
        Write-RunReport 'PASS' $null
        exit 0
    }

    foreach ($row in $plan) {
        if ($row.action -eq 'Skip') { continue }
        $configPath = Join-Path $script:runRoot ("config\{0}.json" -f $row.role)
        New-RoleConfiguration $row.role $configPath $row.baseConfig
        $row | Add-Member -NotePropertyName preparedConfig -NotePropertyValue $configPath -Force
    }

    foreach ($row in $plan) {
        if ($row.action -eq 'Skip') { continue }
        $result = Invoke-RoleTool $row.role 'Preflight' $row.preparedConfig
        $row.status = 'PREFLIGHT_PASS'
        $row.log = $result.log
    }

    $completed = New-Object System.Collections.Generic.List[object]
    foreach ($row in $plan) {
        try {
            if ($row.action -eq 'Skip') {
                $row.status = 'SKIPPED_ALREADY_CURRENT'
                $result = Invoke-RoleTool $row.role 'Verify' $null
                $row.report = $result.report
                $row.log = $result.log
                continue
            }
            $roleAction = if ($row.action -eq 'Reuse') { 'Upgrade' } else { $row.action }
            $result = Invoke-RoleTool $row.role $roleAction $row.preparedConfig -ReuseExistingRelease:($row.action -eq 'Reuse')
            $row.status = 'PASS'
            $row.report = $result.report
            $row.log = $result.log
            $completed.Add([pscustomobject]@{ role = $row.role; action = $row.action; report = $result.report })
        } catch {
            $row.status = 'FAIL'
            $row.error = $_.Exception.Message
            $script:runReport['roles'] = $plan.ToArray()
            $rollbackResults = Invoke-BatchRollback ($completed.ToArray())
            $script:runReport['rollbackResults'] = $rollbackResults
            $rollbackFailures = @($rollbackResults | Where-Object status -eq 'FAIL')
            $message = $_.Exception.Message
            if ($rollbackFailures.Count -gt 0) {
                $message += '; batch rollback failures: ' + (($rollbackFailures | ForEach-Object { $_.role + ': ' + $_.error }) -join '; ')
            }
            $script:runReport['summary'] = 'Deployment stopped; roles upgraded earlier in this run were requested to roll back.'
            Write-RunReport 'FAIL' $message
            throw $message
        }
    }

    try {
        foreach ($row in $plan) {
            $result = Invoke-RoleTool $row.role 'Verify' $null
            $row.status = if ($row.status -eq 'SKIPPED_ALREADY_CURRENT') { 'PASS_ALREADY_CURRENT' } else { 'PASS' }
            $row.report = $result.report
        }
        $health = Get-CenterHealth
    } catch {
        $failedMessage = 'Final verification failed after the role switches: ' + $_.Exception.Message
        $rollbackResults = Invoke-BatchRollback ($completed.ToArray())
        $script:runReport['rollbackResults'] = $rollbackResults
        $rollbackFailures = @($rollbackResults | Where-Object status -eq 'FAIL')
        if ($rollbackFailures.Count -gt 0) {
            $failedMessage += '; batch rollback failures: ' + (($rollbackFailures | ForEach-Object { $_.role + ': ' + $_.error }) -join '; ')
        }
        $script:runReport['roles'] = $plan.ToArray()
        $script:runReport['summary'] = 'Final verification failed; roles upgraded in this run were requested to roll back.'
        Write-RunReport 'FAIL' $failedMessage
        throw $failedMessage
    }
    $script:runReport['roles'] = $plan.ToArray()
    $script:runReport['summary'] = "All assigned roles deployed and verified; center health=$($health.status), schema=$($health.schema)."
    Write-RunReport 'PASS' $null

    $preparedDirectory = Join-Path $script:runRoot 'config'
    if (Test-Path -LiteralPath $preparedDirectory) {
        Remove-Item -LiteralPath $preparedDirectory -Recurse -Force
    }
    Write-Host "deploy-monitoring-node-done status=PASS node=$($node.name) roles=$($selectedRoles -join ',')"
    exit 0
} catch {
    $message = $_.Exception.Message
    $diagnostic = if ($_.ScriptStackTrace) { $message + ' @ ' + $_.ScriptStackTrace } else { $message }
    if ($script:runReport -and $script:summaryPath) {
        try { Write-RunReport 'FAIL' $diagnostic } catch {}
    }
    Write-Host "deploy-monitoring-node-failed: $diagnostic"
    exit 1
}
