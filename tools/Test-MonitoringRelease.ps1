[CmdletBinding()]
param([string]$OutputRoot)
$ErrorActionPreference = 'Stop'
if (-not $OutputRoot) { $OutputRoot=Join-Path (Split-Path -Parent $PSScriptRoot) 'out\release-contract-tests' }
. (Join-Path $PSScriptRoot 'MonitoringRelease.Common.ps1')
. (Join-Path $PSScriptRoot 'MonitoringRelease.Roles.ps1')
$root = Join-Path $OutputRoot ([guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $root -Force | Out-Null
$cases = New-Object System.Collections.Generic.List[object]
function Case([string]$name, [scriptblock]$body) {
    try { & $body; $cases.Add([pscustomobject]@{ name=$name; pass=$true }) }
    catch { $cases.Add([pscustomobject]@{ name=$name; pass=$false; error=$_.Exception.Message }) }
}
function Reject([scriptblock]$body) {
    $rejected = $false
    try { & $body | Out-Null } catch { $rejected = $true }
    if (-not $rejected) { throw 'Expected rejection' }
}
Set-Content -LiteralPath (Join-Path $root 'app.dll') -Value 'release-binary-fixture'
& (Join-Path $PSScriptRoot 'New-MonitoringReleaseManifest.ps1') -PackageDir $root -Version 'test.1' -SchemaVersion '67'
Case 'valid manifest' { Test-MonitoringPackage $root 'test.1' | Out-Null }
Case 'PowerShell filesystem drive resolves to native package path' {
    $driveName='SpmReleaseTest'+[guid]::NewGuid().ToString('N').Substring(0,8)
    try {
        New-PSDrive -Name $driveName -PSProvider FileSystem -Root $root | Out-Null
        $mapped=$driveName+':\'
        & (Join-Path $PSScriptRoot 'New-MonitoringReleaseManifest.ps1') -PackageDir $mapped -Version 'test.1' -SchemaVersion '67'
        $m=Test-MonitoringPackage $mapped 'test.1'
        if ($m.fileCount -ne 1 -or $m.files[0].path -ne 'app.dll') { throw 'Mapped filesystem path corrupted manifest entries' }
    } finally { Remove-PSDrive -Name $driveName -ErrorAction SilentlyContinue }
}
Case 'wrong version rejected' { Reject { Test-MonitoringPackage $root 'test.2' } }
Case 'parent path rejected' { Reject { Resolve-MonitoringChildPath $root '..\other.dll' } }
Case 'absolute path rejected' { Reject { Resolve-MonitoringChildPath $root 'C:\Windows\file.dll' } }
Case 'alternate data stream rejected' { Reject { Resolve-MonitoringChildPath $root 'app.dll:stream' } }
Case 'extra binary rejected' {
    Set-Content -LiteralPath (Join-Path $root 'extra.dll') -Value extra
    Reject { Test-MonitoringPackage $root 'test.1' }
}
Case 'manifest regeneration excludes itself and counts accurately' {
    & (Join-Path $PSScriptRoot 'New-MonitoringReleaseManifest.ps1') -PackageDir $root -Version 'test.1' -SchemaVersion '67'
    $m = Test-MonitoringPackage $root 'test.1'
    if ($m.fileCount -ne 2 -or $m.files.Count -ne 2) { throw 'Manifest file count mismatch' }
}
Case 'changed binary rejected' {
    Add-Content -LiteralPath (Join-Path $root 'app.dll') -Value tampered
    Reject { Test-MonitoringPackage $root 'test.1' }
}
Case 'service DLL path with spaces' {
    $path = Get-MonitoringServiceConfigurationDirectory '"C:\Program Files\dotnet\dotnet.exe" "D:\Monitoring App\release\Monitoring.Agent.dll"'
    if ($path -ne 'D:\Monitoring App\release') { throw 'DLL directory parsed incorrectly' }
}
Case 'unsafe service command rejected' {
    Reject { Get-MonitoringServiceConfigurationDirectory 'cmd /c arbitrary-command' }
}
Case 'configuration overlays survive an upgrade' {
    $old = Join-Path $root 'old'
    $new = Join-Path $root 'new'
    New-Item -ItemType Directory -Path $old,$new | Out-Null
    Set-Content (Join-Path $old 'appsettings.json') '{"Agent":{"AgentId":"existing"}}'
    Set-Content (Join-Path $old 'appsettings.Production.json') '{"Agent":{"ServerId":123}}'
    Copy-MonitoringConfiguration $old $new
    if (@(Get-ChildItem -LiteralPath $new -File).Count -ne 2) { throw 'Configuration lost' }
    if ((Get-FileHash (Join-Path $old 'appsettings.Production.json')).Hash -ne
        (Get-FileHash (Join-Path $new 'appsettings.Production.json')).Hash) { throw 'Overlay changed' }
}
Case 'schema migration is skipped only when target schema is recorded' {
    if ((Get-MonitoringSchemaMigrationAction $true $true) -ne 'Skip') { throw 'Applied schema was not skipped' }
    if ((Get-MonitoringSchemaMigrationAction $false $true) -ne 'Apply') { throw 'Pending schema was not applied' }
    if ((Get-MonitoringSchemaMigrationAction $false $false) -ne 'Reject') { throw 'Missing prerequisite schema was not rejected' }
}
Case 'rollback target can be reused only when package hashes still match' {
    $package = Join-Path $root 'reuse-package'
    $installed = Join-Path $root 'reuse-installed'
    New-Item -ItemType Directory -Path $package,$installed -Force | Out-Null
    Set-Content -LiteralPath (Join-Path $package 'app.dll') -Value 'immutable-release'
    & (Join-Path $PSScriptRoot 'New-MonitoringReleaseManifest.ps1') -PackageDir $package `
        -Version 'test.reuse' -SchemaVersion '69' | Out-Null
    Copy-Item -LiteralPath (Join-Path $package 'app.dll') -Destination $installed
    Copy-Item -LiteralPath (Join-Path $package 'manifest.json') -Destination $installed
    Set-Content -LiteralPath (Join-Path $installed 'appsettings.json') -Value '{"role":"test"}'
    $manifest = Test-MonitoringInstalledRelease -PackageDir $package -ReleaseDir $installed
    if ($manifest.version -ne 'test.reuse') { throw 'Reusable release version was lost' }
    Add-Content -LiteralPath (Join-Path $installed 'app.dll') -Value tampered
    Reject { Test-MonitoringInstalledRelease -PackageDir $package -ReleaseDir $installed }
}
Case 'one-file release archive carries root metadata and verifies on extraction' {
    $source = Join-Path $root 'archive-source'
    $archive = Join-Path $root 'archive-source.zip'
    $extracted = Join-Path $root 'archive-extracted'
    New-Item -ItemType Directory -Path $source -Force | Out-Null
    @{ version='archive.test'; schemaVersion=69; roles=@() } |
        ConvertTo-Json | Set-Content -LiteralPath (Join-Path $source 'release.json') -Encoding UTF8
    Set-Content -LiteralPath (Join-Path $source 'payload.txt') -Value 'archive-payload'
    $created = New-MonitoringReleaseArchive -ReleaseDir $source -ArchivePath $archive
    if (-not (Test-Path -LiteralPath $created.sidecar)) { throw 'Archive hash sidecar was not created' }
    if ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ine $created.sha256) {
        throw 'Archive hash changed after creation'
    }
    $expanded = Expand-MonitoringReleaseArchive -ArchivePath $archive -DestinationPath $extracted
    if ($expanded.release.version -ne 'archive.test' -or
        (Get-Content -LiteralPath (Join-Path $extracted 'payload.txt') -Raw).Trim() -ne 'archive-payload') {
        throw 'Archive extraction lost package content'
    }
    Reject { Expand-MonitoringReleaseArchive -ArchivePath $archive -DestinationPath $extracted }
}
Case 'one-command planner discovers every assigned role in safe order without applying' {
    $plannerRoot = Join-Path $root 'planner-release'
    $packageRoles = @('Center','Worker','WfeAgent','SqlCollector','FarmInventory')
    New-Item -ItemType Directory -Path $plannerRoot -Force | Out-Null
    foreach ($role in $packageRoles) {
        $package = Join-Path $plannerRoot $role
        New-Item -ItemType Directory -Path $package -Force | Out-Null
        Set-Content -LiteralPath (Join-Path $package 'app.dll') -Value "package-$role"
        & (Join-Path $PSScriptRoot 'New-MonitoringReleaseManifest.ps1') -PackageDir $package `
            -Version 'test.2' -SchemaVersion '69' | Out-Null
    }
    $release = [ordered]@{
        version = 'test.2'
        schemaVersion = 69
        roles = $packageRoles
        completedUtc = [DateTime]::UtcNow.ToString('o')
        environmentConfigurationIncluded = $false
    }
    $release | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $plannerRoot 'release.json') -Encoding UTF8
    $plannerTools = Join-Path $plannerRoot 'tools'
    New-Item -ItemType Directory -Path $plannerTools -Force | Out-Null
    foreach ($toolName in @('MonitoringRelease.Common.ps1','Install-MonitoringRole.ps1',
        'MonitoringRelease.Roles.ps1','New-MonitoringConfiguration.ps1')) {
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot $toolName) -Destination $plannerTools
    }
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Deploy-Monitoring.ps1') -Destination $plannerRoot
    $environment = [ordered]@{
        centerBaseUrl = 'https://monitoring.example.invalid'
        monitoringSql = @{ server='sql.example.invalid'; database='Monitor' }
        centerIis = @{ siteName='MonitoringPlannerMissingSite'; poolName='MonitoringPlannerMissingPool' }
        diagnostics = @{ allowCapture=$false; operators=@(); operatorGroups=@() }
        modules = @{
            WfeAgent=@('ProcessMonitoring')
            SqlCollector=@('Connections')
            FarmInventory=@('PlatformHealth')
        }
        nodes = @(@{
            name='TEST-NODE'
            address='test-node.invalid'
            roles=$packageRoles
            agentId='TEST-AGENT'
            sqlAgentId='TEST-SQL'
            sqlServerId=7
            farmAgentId='TEST-FARM'
        })
    }
    $environmentPath = Join-Path $root 'planner-environment.json'
    $environment | ConvertTo-Json -Depth 12 |
        Set-Content -LiteralPath $environmentPath -Encoding UTF8
    $reportRoot = Join-Path $root 'planner-reports'
    $powerShellPath = (Get-Process -Id $PID).Path
    & $powerShellPath -NoLogo -NoProfile -ExecutionPolicy Bypass -File `
        (Join-Path $plannerRoot 'Deploy-Monitoring.ps1') `
        -Action Deploy -EnvironmentPath $environmentPath -ReleaseRoot $plannerRoot `
        -NodeName TEST-NODE -InstallRoot (Join-Path $root 'planner-install') `
        -ReportRoot $reportRoot -PlanOnly *> (Join-Path $root 'planner.log')
    if ($LASTEXITCODE -ne 0) { throw 'Planner returned a non-zero exit code' }
    $summaryFile = @(Get-ChildItem -LiteralPath $reportRoot -Filter 'summary.json' -Recurse |
        Sort-Object LastWriteTime -Descending | Select-Object -First 1)
    if ($summaryFile.Count -ne 1) { throw 'Planner summary was not created' }
    $summary = Get-Content -LiteralPath $summaryFile[0].FullName -Raw | ConvertFrom-Json
    if ($summary.status -ne 'PLAN_READY' -or $summary.planOnly -ne $true) {
        throw 'Planner did not report a read-only plan'
    }
    $actualRoles = @($summary.roles | ForEach-Object { $_.role })
    if (($actualRoles -join ',') -ne ($packageRoles -join ',')) {
        throw 'Planner role order is incorrect'
    }
    if (@($summary.roles | Where-Object { $_.action -ne 'Install' }).Count -ne 0) {
        throw 'Planner did not identify fresh installs'
    }
    $plannerOutput = Get-Content -LiteralPath (Join-Path $root 'planner.log') -Raw
    if ($plannerOutput -notmatch '(?m)^Center\s+Install\s+') {
        throw 'Planner did not print a usable role plan'
    }
}
Case 'one-command planner rejects an unknown node before changes' {
    $plannerRoot = Join-Path $root 'planner-release'
    $environmentPath = Join-Path $root 'planner-environment.json'
    $powerShellPath = (Get-Process -Id $PID).Path
    & $powerShellPath -NoLogo -NoProfile -ExecutionPolicy Bypass -File `
        (Join-Path $plannerRoot 'Deploy-Monitoring.ps1') `
        -Action Deploy -EnvironmentPath $environmentPath -ReleaseRoot $plannerRoot `
        -NodeName NOT-IN-ENVIRONMENT -InstallRoot (Join-Path $root 'planner-install') `
        -ReportRoot (Join-Path $root 'planner-reject') -PlanOnly *> (Join-Path $root 'planner-reject.log')
    if ($LASTEXITCODE -eq 0) { throw 'Planner accepted an unknown node' }
}
$cases | Format-Table -AutoSize
$report = Join-Path $OutputRoot 'latest.json'
$cases | ConvertTo-Json | Set-Content -LiteralPath $report -Encoding UTF8
if (@($cases | Where-Object { -not $_.pass }).Count) { throw "Release contract tests failed; report=$report" }
exit 0
