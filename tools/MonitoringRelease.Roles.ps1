# Role switches used by Install-MonitoringRole. No work runs while dot-sourcing.
function Set-MonitoringPoolState([string]$Name,[ValidateSet('Started','Stopped')][string]$Desired) {
    $deadline=[DateTime]::UtcNow.AddSeconds(30)
    do {
        $current=(Get-WebAppPoolState -Name $Name).Value
        if ($current -eq $Desired) { return }
        if ($current -eq 'Started' -and $Desired -eq 'Stopped') { Stop-WebAppPool -Name $Name }
        elseif ($current -eq 'Stopped' -and $Desired -eq 'Started') { Start-WebAppPool -Name $Name }
        # Starting/Stopping are asynchronous; sending the opposite control now fails with 0x80070425.
        Start-Sleep -Milliseconds 250
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "IIS pool $Name did not become $Desired within 30 seconds"
}
function New-MonitoringStagedDirectory {
    $release=Resolve-MonitoringChildPath $InstallRoot "releases\$Role\$Version"
    if (Test-Path -LiteralPath $release) {
        if (-not $ReuseExistingRelease) {
            throw "Release directory exists: $release; use a new version or explicitly reuse it"
        }
        $null=Test-MonitoringInstalledRelease -PackageDir $PackageDir -ReleaseDir $release
        Add-Check 'release_reused' $true "Existing immutable release hashes verified: $release"
        return $release
    }
    New-Item -ItemType Directory -Path (Split-Path -Parent $release) -Force | Out-Null
    & robocopy $PackageDir $release /E /NFL /NDL /NJH /NJS /NP | Out-Null
    if ($LASTEXITCODE -ge 8) { throw 'Release copy failed' }
    return $release
}
function Protect-MonitoringConfiguration([string]$directory,[string[]]$accounts) {
    foreach ($file in @(Get-ChildItem -LiteralPath $directory -File | Where-Object {
        $_.Name -like 'appsettings*.json' -or $_.Name -eq 'accesscollector.config.json' })) {
        # Restrict the file before startup. Do not reserialize or expose configuration values.
        $acl=New-Object Security.AccessControl.FileSecurity
        $acl.SetAccessRuleProtection($true,$false)
        foreach ($sid in @([Security.Principal.WindowsIdentity]::GetCurrent().User,
            (New-Object Security.Principal.SecurityIdentifier('S-1-5-18')),
            (New-Object Security.Principal.SecurityIdentifier('S-1-5-32-544')))) {
            $acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule($sid,'FullControl','Allow')))
        }
        foreach ($account in $accounts) {
            if ($account) { $acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule($account,'ReadAndExecute','Allow'))) }
        }
        Set-Acl -LiteralPath $file.FullName -AclObject $acl
    }
}
function Save-MonitoringSwitchState($state) {
    $state | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $statePath -Encoding UTF8
    if (Test-Path -LiteralPath ($statePath+'.pending')) { Remove-Item -LiteralPath ($statePath+'.pending') -Force }
    $script:serviceVerified=$true
}
function Copy-MonitoringAdditionalWebContent([string]$Source,[string]$Destination) {
    $item=Get-Item -LiteralPath $Source
    if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Preserved web content must not contain reparse points' }
    if ($item.PSIsContainer) {
        if (Test-Path -LiteralPath $Destination -PathType Leaf) { throw 'Preserved directory conflicts with a packaged file' }
        New-Item -ItemType Directory -Path $Destination -Force | Out-Null
        foreach ($child in Get-ChildItem -LiteralPath $Source -Force) {
            Copy-MonitoringAdditionalWebContent $child.FullName (Join-Path $Destination $child.Name)
        }
    } elseif (-not (Test-Path -LiteralPath $Destination)) {
        New-Item -ItemType Directory -Path (Split-Path -Parent $Destination) -Force | Out-Null
        Copy-Item -LiteralPath $Source -Destination $Destination
    }
}
function Get-MonitoringSchemaMigrationAction([bool]$HasTarget,[bool]$HasPrerequisite) {
    if ($HasTarget) { return 'Skip' }
    if ($HasPrerequisite) { return 'Apply' }
    return 'Reject'
}
function Invoke-MonitoringReleaseSchema([string]$ReleaseDirectory) {
    $config=Get-Content -LiteralPath (Join-Path $ReleaseDirectory 'appsettings.json') -Raw | ConvertFrom-Json
    if ($config.Monitoring.AutoMigrate -eq $true) { return }
    $connectionString=[regex]::Replace([string]$config.Monitoring.ConnectionString,'\$\{([A-Za-z_][A-Za-z0-9_]*)\}',{
        param($match)
        $value=[Environment]::GetEnvironmentVariable($match.Groups[1].Value)
        if ($null -eq $value) { throw 'Monitoring database environment variable is missing' }
        return $value
    })
    foreach ($overlay in Get-ChildItem -LiteralPath $ReleaseDirectory -File -Filter 'appsettings.*.json') {
        $json=Get-Content -LiteralPath $overlay.FullName -Raw | ConvertFrom-Json
        if ($json.Monitoring.ConnectionString) { throw 'Explicit database override in appsettings overlay requires reconciliation before schema upgrade' }
    }
    $environmentOverride=[Environment]::GetEnvironmentVariable('Monitoring__ConnectionString')
    if ($environmentOverride -and $environmentOverride -ne $connectionString) { throw 'Database environment override differs from release configuration' }
    $builder=New-Object System.Data.SqlClient.SqlConnectionStringBuilder($connectionString)
    if ($builder['Initial Catalog'] -ne $topology.monitoringSql.database) { throw 'Release configuration database does not match environment file' }
    $builder['Connect Timeout']=10
    $connection=New-Object System.Data.SqlClient.SqlConnection($builder.ConnectionString)
    $transaction=$null
    try {
        $connection.Open()
        $command=$connection.CreateCommand();$command.CommandTimeout=15
        $command.CommandText="SELECT COUNT(*) FROM dbo.schema_migration_history WHERE script_name=N'69_shared_agent_sql_login.sql'"
        $has69=[int]$command.ExecuteScalar() -eq 1
        if ((Get-MonitoringSchemaMigrationAction $has69 $false) -eq 'Skip') {
            Add-Check 'schema_69' $true 'Schema 69 already recorded; migration execution skipped'
            return
        }
        $command.CommandText="SELECT COUNT(*) FROM dbo.schema_migration_history WHERE script_name=N'68_process_activity.sql'"
        $has68=[int]$command.ExecuteScalar() -eq 1
        if ((Get-MonitoringSchemaMigrationAction $has68 $false) -eq 'Reject') {
            $command.CommandText="SELECT COUNT(*) FROM dbo.schema_migration_history WHERE script_name=N'67_sql_overview_indexes.sql'"
            $has67=[int]$command.ExecuteScalar() -eq 1
            if ((Get-MonitoringSchemaMigrationAction $has68 $has67) -eq 'Reject') {
                throw 'Explicit schema upgrade requires schema 67 or 68'
            }
        }
        # Only a pending migration needs the deployment identity. A normal
        # application-directory upgrade remains possible for a running account
        # that is correctly denied DDL.
        $directSqlCredential = (-not [string]::IsNullOrWhiteSpace([string]$topology.monitoringSql.username) -and
            -not [string]::IsNullOrWhiteSpace([string]$topology.monitoringSql.password))
        if (-not $directSqlCredential -and $topology.monitoringSql.connectionStringEnv) {
            $deploymentConnection=Resolve-MonitoringSecretValue -SecretsPath $SecretsPath `
                -Name $topology.monitoringSql.connectionStringEnv -Required
            if ([string]::IsNullOrWhiteSpace($deploymentConnection)) { throw 'Deployment database connection is required because schema 68 is not applied' }
            $connection.Dispose();$connection=$null
            $builder=New-Object System.Data.SqlClient.SqlConnectionStringBuilder($deploymentConnection)
            if ($builder['Initial Catalog'] -ne $topology.monitoringSql.database) { throw 'Deployment database does not match environment file' }
            $builder['Connect Timeout']=10
            $connection=New-Object System.Data.SqlClient.SqlConnection($builder.ConnectionString)
            $connection.Open();$command=$connection.CreateCommand();$command.CommandTimeout=15
        }
        $transaction=$connection.BeginTransaction();$command.Transaction=$transaction
        $command.CommandText='SET LOCK_TIMEOUT 5000; SET XACT_ABORT ON;';$null=$command.ExecuteNonQuery()
        $schemaFiles = if ($has68) { @('69_shared_agent_sql_login.sql') }
            else { @('68_process_activity.sql','69_shared_agent_sql_login.sql') }
        foreach ($schemaFile in $schemaFiles) {
            $sql=Get-Content -LiteralPath (Join-Path $ReleaseDirectory ('schema\' + $schemaFile)) -Raw
            foreach ($batch in [regex]::Split($sql,'(?im)^\s*GO\s*$')) {
                if ([string]::IsNullOrWhiteSpace($batch)) { continue }
                $command.CommandText=$batch;$null=$command.ExecuteNonQuery()
            }
        }
        $transaction.Commit();$transaction=$null
        Add-Check 'schema_69' $true 'Applied the shared SQL account migration; existing manual migration policy preserved'
    } catch {
        if ($transaction) { try { $transaction.Rollback() } catch {} }
        throw
    } finally { if ($connection) { $connection.Dispose() } }
}
function Invoke-CenterSwitch {
    Import-Module WebAdministration -ErrorAction Stop
    $siteName=if ($topology.centerIis.siteName) { $topology.centerIis.siteName } else { 'SharePointMonitoring' }
    $poolName=if ($topology.centerIis.poolName) { $topology.centerIis.poolName } else { 'MonitoringCenterPool' }
    $site=Get-Website -Name $siteName -ErrorAction SilentlyContinue
    if (-not $site) {
        # Creating TLS bindings/certificates and authentication is a separate, explicit IIS provisioning step.
        throw "Provision IIS site '$siteName' and dedicated pool '$poolName' before installing Center"
    }
    if ($site.ApplicationPool -ne $poolName) { throw 'Configured IIS pool does not match the existing site' }
    $other=@(Get-Website | Where-Object { $_.Name -ne $siteName -and $_.ApplicationPool -eq $poolName })
    $applications=@(Get-WebApplication | Where-Object { $_.ApplicationPool -eq $poolName })
    if ($other.Count -or $applications.Count) { throw 'Center requires a dedicated IIS pool; switch would affect another application' }
    $old=[Environment]::ExpandEnvironmentVariables([string]$site.PhysicalPath)
    $authFilter='system.webServer/security/authentication/windowsAuthentication'
    $anonymousFilter='system.webServer/security/authentication/anonymousAuthentication'
    $oldWindowsAuth=[bool](Get-WebConfigurationProperty -PSPath 'MACHINE/WEBROOT/APPHOST' -Location $siteName -Filter $authFilter -Name enabled).Value
    $oldAnonymousAuth=[bool](Get-WebConfigurationProperty -PSPath 'MACHINE/WEBROOT/APPHOST' -Location $siteName -Filter $anonymousFilter -Name enabled).Value
    $release=New-MonitoringStagedDirectory
    if (-not $ReuseExistingRelease -and (Test-Path -LiteralPath (Join-Path $old 'appsettings.json'))) { Copy-MonitoringConfiguration $old $release }
    if ($ConfigPath) { Copy-Item -LiteralPath $ConfigPath -Destination (Join-Path $release 'appsettings.json') -Force }
    if (-not (Test-Path -LiteralPath (Join-Path $release 'appsettings.json'))) { throw 'Center requires a generated ConfigPath' }
    if (Test-Path -LiteralPath (Join-Path $old 'web.config')) {
        Copy-Item -LiteralPath (Join-Path $old 'web.config') -Destination $release -Force
    }
    # Preserve explicitly named site downloads/add-ins; never restore the previous index/assets over the new web build.
    if (-not $ReuseExistingRelease) {
        foreach ($relative in @($topology.centerIis.preserveWebPaths)) {
            if (-not $relative) { continue }
            $source=Resolve-MonitoringChildPath (Join-Path $old 'wwwroot') $relative
            $target=Resolve-MonitoringChildPath (Join-Path $release 'wwwroot') $relative
            if ($relative -match '^(index\.html|assets)([\\/]|$)') {
                throw 'Preserved web content must not overwrite packaged application assets'
            }
            if (Test-Path -LiteralPath $source) {
                Copy-MonitoringAdditionalWebContent $source $target
            }
        }
    }
    $pool=Get-Item "IIS:\AppPools\$poolName"
    $poolAccount=if ([string]$pool.ProcessModel.IdentityType -in @('SpecificUser','3')) { [string]$pool.ProcessModel.UserName } else { "IIS AppPool\$poolName" }
    & icacls $release /grant "${poolAccount}:(OI)(CI)RX" | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Cannot grant Center pool file access' }
    Protect-MonitoringConfiguration $release @($poolAccount)
    Invoke-MonitoringReleaseSchema $release
    $state=[ordered]@{role=$Role;version=$Version;siteName=$siteName;poolName=$poolName;
        physicalPath=$release;previousPhysicalPath=$old;previousWindowsAuthenticationEnabled=$oldWindowsAuth;
        previousAnonymousAuthenticationEnabled=$oldAnonymousAuth;switchedUtc=[DateTime]::UtcNow.ToString('o')}
    $state | ConvertTo-Json | Set-Content -LiteralPath ($statePath+'.pending') -Encoding UTF8
    try {
        Set-MonitoringPoolState $poolName 'Stopped'
        Set-WebConfigurationProperty -PSPath 'MACHINE/WEBROOT/APPHOST' -Location $siteName -Filter $authFilter -Name enabled -Value $false
        Set-WebConfigurationProperty -PSPath 'MACHINE/WEBROOT/APPHOST' -Location $siteName -Filter $anonymousFilter -Name enabled -Value $true
        Set-ItemProperty "IIS:\Sites\$siteName" -Name physicalPath -Value $release
        $script:verifySinceUtc=[DateTime]::UtcNow
        Set-MonitoringPoolState $poolName 'Started'
        if (-not (Verify-DataPlane $topology $node)) { throw 'New Center failed schema/API/UI verification' }
        Save-MonitoringSwitchState $state
        Add-Check 'center_directory' $true "$old -> $release"
    } catch {
        Set-MonitoringPoolState $poolName 'Stopped'
        Set-WebConfigurationProperty -PSPath 'MACHINE/WEBROOT/APPHOST' -Location $siteName -Filter $authFilter -Name enabled -Value $oldWindowsAuth
        Set-WebConfigurationProperty -PSPath 'MACHINE/WEBROOT/APPHOST' -Location $siteName -Filter $anonymousFilter -Name enabled -Value $oldAnonymousAuth
        Set-ItemProperty "IIS:\Sites\$siteName" -Name physicalPath -Value $old
        Set-MonitoringPoolState $poolName 'Started'
        Add-Check 'automatic_rollback' $true 'Restored previous Center physical path and configuration'
        throw
    }
}
function Get-MonitoringTaskAccount($Task) {
    # Get-ScheduledTask may shorten DOMAIN\Administrator to Administrator.
    # Resolve the persisted SID, otherwise a task update can authenticate as a
    # different local account with the same short name.
    [xml]$definition=Export-ScheduledTask -TaskName $Task.TaskName -TaskPath $Task.TaskPath
    $principal=$definition.SelectSingleNode("//*[local-name()='Principal']/*[local-name()='UserId']")
    if (-not $principal) { throw 'Scheduled task has no persisted user identity' }
    $account=[string]$principal.InnerText
    if ($account -match '^S-1-') {
        $account=(New-Object Security.Principal.SecurityIdentifier($account)).Translate([Security.Principal.NTAccount]).Value
    }
    return $account
}
function Get-MonitoringTaskCredentials($Task) {
    if (-not $Task -or [string]$Task.Principal.LogonType -notin @('Password','InteractiveOrPassword')) { return @{} }
    $account=Get-MonitoringTaskAccount $Task
    # Windows requires the stored task account's password when updating a
    # Password-logon task. Obtain it before disabling or changing the task.
    $password=if ($topology.serviceAccount -and $topology.serviceAccount.password) {
        [string]$topology.serviceAccount.password
    } elseif ($topology.serviceAccount.passwordEnv) {
        Read-ServicePassword $topology.serviceAccount.passwordEnv $account
    } else {
        Read-ServicePassword 'serviceAccount.password' $account
    }
    return @{User=$account;Password=$password}
}
function Get-FarmTaskIdentity {
    $requested=if ($topology.serviceAccount) { [string]$topology.serviceAccount.username } else { '' }
    if (-not [string]::IsNullOrWhiteSpace($requested) -and $requested -notin @('LocalSystem','NT AUTHORITY\SYSTEM')) {
        if ([string]::IsNullOrWhiteSpace([string]$topology.serviceAccount.password)) {
            throw 'Farm service account password is required in environment.json'
        }
        return [pscustomobject]@{ User=$requested; Password=[string]$topology.serviceAccount.password; UseSystem=$false }
    }
    return [pscustomobject]@{ User='SYSTEM'; Password=$null; UseSystem=$true }
}
function Invoke-FarmSwitch {
    $taskName=if ($topology.farmTaskName) { $topology.farmTaskName } else { 'AccessCollector' }
    $task=Get-ScheduledTask -TaskName $taskName -TaskPath '\' -ErrorAction SilentlyContinue
    if ($task -and -not $task.Settings.Enabled) { throw 'Farm task is disabled; resolve maintenance state before upgrading' }
    if ($task -and @($task.Actions).Count -ne 1) { throw 'Expected one Farm task action; refusing to change a multi-action task' }
    $oldAction=if ($task) { $task.Actions[0] } else { $null }
    if ($oldAction -and $oldAction.Execute -notmatch '(?i)Access\.Collector\.exe$') { throw 'Existing Farm task executable is not Access.Collector.exe' }
    if ($oldAction -and $oldAction.Arguments -match '(?i)--config') { throw 'Custom task --config requires explicit migration; preserving the running task' }
    $release=New-MonitoringStagedDirectory
    $targetConfig=Join-Path $release 'accesscollector.config.json'
    if ($ConfigPath) { Copy-Item -LiteralPath $ConfigPath -Destination $targetConfig }
    elseif ($oldAction -and -not $ReuseExistingRelease) { Copy-Item -LiteralPath (Join-Path (Split-Path -Parent $oldAction.Execute) 'accesscollector.config.json') -Destination $targetConfig }
    elseif (-not (Test-Path -LiteralPath $targetConfig)) { throw 'Fresh Farm installation requires ConfigPath' }
    $taskIdentity=Get-FarmTaskIdentity
    $account=$taskIdentity.User
    & icacls $release /grant "${account}:(OI)(CI)RX" | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Cannot grant Farm account file access' }
    Protect-MonitoringConfiguration $release @($account)
    $state=[ordered]@{role=$Role;version=$Version;taskName=$taskName;installDir=$release;
        previousAction=$(if ($oldAction) { @{execute=$oldAction.Execute;arguments=$oldAction.Arguments;workingDirectory=$oldAction.WorkingDirectory} } else { $null });
        switchedUtc=[DateTime]::UtcNow.ToString('o')}
    $state | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath ($statePath+'.pending') -Encoding UTF8
    $changed=$false
    try {
        if ($task) {
            # Avoid aborting an in-flight inventory cycle or overlapping old/new binaries.
            Disable-ScheduledTask -TaskName $taskName -TaskPath '\' | Out-Null
            $deadline=[DateTime]::UtcNow.AddSeconds($VerifyTimeoutSeconds)
            $scheduler=New-Object -ComObject Schedule.Service
            $scheduler.Connect()
            while ($scheduler.GetFolder('\').GetTask($taskName).GetInstances(0).Count -gt 0) {
                if ([DateTime]::UtcNow -gt $deadline) { throw 'Previous Farm cycle still running; release postponed' }
                Start-Sleep -Seconds 2
            }
            $args=if ($oldAction.Arguments) { $oldAction.Arguments } else { '--console --once' }
            $action=New-ScheduledTaskAction -Execute (Join-Path $release 'Access.Collector.exe') -Argument $args -WorkingDirectory $release
            if ($taskIdentity.UseSystem) {
                $principal=New-ScheduledTaskPrincipal -UserId 'SYSTEM' -LogonType ServiceAccount -RunLevel Highest
                Set-ScheduledTask -TaskName $taskName -TaskPath '\' -Action $action -Principal $principal | Out-Null
            } else {
                Set-ScheduledTask -TaskName $taskName -TaskPath '\' -Action $action -User $account -Password $taskIdentity.Password -RunLevel Highest | Out-Null
            }
        } else {
            $action=New-ScheduledTaskAction -Execute (Join-Path $release 'Access.Collector.exe') -Argument '--console --once' -WorkingDirectory $release
            $trigger=New-ScheduledTaskTrigger -Once -At (Get-Date).AddMinutes(15) -RepetitionInterval (New-TimeSpan -Minutes 15)
            $settings=New-ScheduledTaskSettingsSet -MultipleInstances IgnoreNew -ExecutionTimeLimit (New-TimeSpan -Minutes 30)
            if ($taskIdentity.UseSystem) {
                $principal=New-ScheduledTaskPrincipal -UserId 'SYSTEM' -LogonType ServiceAccount -RunLevel Highest
                Register-ScheduledTask -TaskName $taskName -TaskPath '\' -Action $action -Trigger $trigger -Settings $settings -Principal $principal | Out-Null
            } else {
                Register-ScheduledTask -TaskName $taskName -TaskPath '\' -Action $action -Trigger $trigger -Settings $settings -User $account -Password $taskIdentity.Password -RunLevel Highest | Out-Null
            }
        }
        $changed=$true
        Enable-ScheduledTask -TaskName $taskName -TaskPath '\' | Out-Null
        $script:verifySinceUtc=[DateTime]::UtcNow
        Start-ScheduledTask -TaskName $taskName -TaskPath '\'
        if (-not (Verify-DataPlane $topology $node)) { throw 'New Farm release did not produce a fresh snapshot' }
        Save-MonitoringSwitchState $state
        Add-Check 'farm_directory' $true $release
    } catch {
        if ($changed) {
            Stop-ScheduledTask -TaskName $taskName -TaskPath '\' -ErrorAction SilentlyContinue
            if ($oldAction) {
                Set-ScheduledTask -TaskName $taskName -TaskPath '\' -Action $oldAction | Out-Null
                Add-Check 'automatic_rollback' $true 'Restored previous Farm task action'
            } else { Disable-ScheduledTask -TaskName $taskName -TaskPath '\' | Out-Null }
        }
        if ($task -and $task.Settings.Enabled) {
            Enable-ScheduledTask -TaskName $taskName -TaskPath '\' | Out-Null
            if ($changed) { Start-ScheduledTask -TaskName $taskName -TaskPath '\' }
        }
        throw
    }
}

function Invoke-MonitoringRollback {
    if (-not (Test-Path -LiteralPath $statePath)) { throw 'No committed deployment state exists for this role' }
    $state=ConvertTo-MonitoringMap (Get-Content -LiteralPath $statePath -Raw | ConvertFrom-Json)
    if ($state.role -ne $Role) { throw 'Deployment state role mismatch' }
    if ($state.rolledBackUtc) { throw 'This release has already been rolled back' }
    switch ($Role) {
        'Center' {
            Import-Module WebAdministration -ErrorAction Stop
            if (-not $state.previousPhysicalPath -or -not (Test-Path -LiteralPath $state.previousPhysicalPath)) { throw 'Previous Center directory is missing' }
            if ((Get-Website -Name $state.siteName).PhysicalPath -ne $state.physicalPath) { throw 'Center path changed outside installer; refusing stale rollback' }
            Set-MonitoringPoolState $state.poolName 'Stopped'
            if ($state.ContainsKey('previousWindowsAuthenticationEnabled')) {
                Set-WebConfigurationProperty -PSPath 'MACHINE/WEBROOT/APPHOST' -Location $state.siteName -Filter 'system.webServer/security/authentication/windowsAuthentication' -Name enabled -Value ([bool]$state.previousWindowsAuthenticationEnabled)
            }
            if ($state.ContainsKey('previousAnonymousAuthenticationEnabled')) {
                Set-WebConfigurationProperty -PSPath 'MACHINE/WEBROOT/APPHOST' -Location $state.siteName -Filter 'system.webServer/security/authentication/anonymousAuthentication' -Name enabled -Value ([bool]$state.previousAnonymousAuthenticationEnabled)
            }
            Set-ItemProperty "IIS:\Sites\$($state.siteName)" -Name physicalPath -Value $state.previousPhysicalPath
            $script:verifySinceUtc=[DateTime]::UtcNow
            Set-MonitoringPoolState $state.poolName 'Started'
        }
        'FarmInventory' {
            if (-not $state.previousAction -or -not (Test-Path -LiteralPath $state.previousAction.execute)) { throw 'Previous Farm action is missing' }
            $task=Get-ScheduledTask -TaskName $state.taskName -TaskPath '\'
            if ($task.Actions[0].Execute -ne (Join-Path $state.installDir 'Access.Collector.exe')) { throw 'Farm task changed outside installer; refusing stale rollback' }
            $taskCredentials=Get-MonitoringTaskCredentials $task
            Disable-ScheduledTask -TaskName $state.taskName -TaskPath '\' | Out-Null
            Stop-ScheduledTask -TaskName $state.taskName -TaskPath '\'
            $actionArgs=@{ Execute=$state.previousAction.execute }
            if ($state.previousAction.arguments) { $actionArgs.Argument=$state.previousAction.arguments }
            if ($state.previousAction.workingDirectory) { $actionArgs.WorkingDirectory=$state.previousAction.workingDirectory }
            Set-ScheduledTask -TaskName $state.taskName -TaskPath '\' -Action (New-ScheduledTaskAction @actionArgs) @taskCredentials | Out-Null
            Enable-ScheduledTask -TaskName $state.taskName -TaskPath '\' | Out-Null
            $script:verifySinceUtc=[DateTime]::UtcNow
            Start-ScheduledTask -TaskName $state.taskName -TaskPath '\'
        }
        default {
            if (-not $state.previousImagePath) { throw 'Previous service image path is missing' }
            $null=Get-MonitoringServiceConfigurationDirectory $state.previousImagePath
            $reg="HKLM:\SYSTEM\CurrentControlSet\Services\$($state.serviceName)"
            if ((Get-ItemProperty -LiteralPath $reg).ImagePath -ne $state.imagePath) { throw 'Service image changed outside installer; refusing stale rollback' }
            Stop-Service -Name $state.serviceName -Force
            Set-ItemProperty -LiteralPath $reg -Name ImagePath -Value $state.previousImagePath
            $script:verifySinceUtc=[DateTime]::UtcNow
            Start-Service -Name $state.serviceName
            (Get-Service $state.serviceName).WaitForStatus('Running',[TimeSpan]::FromSeconds(30))
        }
    }
    if (-not (Verify-DataPlane $topology $node)) { throw 'Previous release restored, but data verification is not yet successful; investigate before proceeding' }
    $state.rolledBackUtc=[DateTime]::UtcNow.ToString('o')
    Save-MonitoringSwitchState $state
    Add-Check 'rollback' $true 'Previous version restored and fresh data verified'
}
