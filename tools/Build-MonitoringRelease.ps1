<#
.SYNOPSIS
Build an immutable, role-based release from this checkout. Environment configuration is supplied at installation.
.EXAMPLE
.\tools\Build-MonitoringRelease.ps1 -Version 1.0.0 -DotnetPath dotnet -SharePointSomReferencePath C:\BuildReferences\SharePoint16
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$')][string]$Version,
    [ValidateSet('Center','Worker','WfeAgent','SqlCollector','FarmInventory')][string[]]$Roles = @('Center','Worker','WfeAgent','SqlCollector','FarmInventory'),
    [string]$OutputParent,
    [string]$DotnetPath = 'dotnet',
    [string]$SharePointSomReferencePath,
    [string]$PackageSource,
    [switch]$IncludeConfigurationTemplates
)
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot 'MonitoringRelease.Common.ps1')
$repo=Split-Path -Parent $PSScriptRoot
if (-not $OutputParent) { $OutputParent=Join-Path $repo 'release' }
$release=Resolve-MonitoringChildPath $OutputParent $Version
if (Test-Path -LiteralPath $release) { throw "Release already exists; choose a new version: $release" }
$sdk=& $DotnetPath --version
if ($LASTEXITCODE -ne 0 -or $sdk -notmatch '^10\.') { throw '.NET 10 SDK is required on the build machine' }
if ($Roles -contains 'FarmInventory' -and (-not $SharePointSomReferencePath -or
    -not (Test-Path -LiteralPath (Join-Path $SharePointSomReferencePath 'Microsoft.SharePoint.dll')))) {
    throw 'FarmInventory requires matching SharePoint 16 SOM reference assemblies; a build without SOM is not a production Farm package'
}
New-Item -ItemType Directory -Path $release -Force | Out-Null
$schema=Get-ChildItem -LiteralPath (Join-Path $repo 'sql') -Filter '*.sql' |
    Where-Object Name -match '^\d+_' | ForEach-Object { [int]($_.Name.Split('_')[0]) } | Measure-Object -Maximum
$projects=@{ Center='Monitoring.Api'; Worker='Monitoring.Worker'; WfeAgent='Monitoring.Agent'; SqlCollector='Monitoring.SqlCollector'; FarmInventory='Access.Collector' }
foreach ($role in @($Roles | Select-Object -Unique)) {
    $package=Resolve-MonitoringChildPath $release $role
    $project=Join-Path $repo ("src\{0}\{0}.csproj" -f $projects[$role])
    $restoreArguments=@()
    if ($PackageSource) { $restoreArguments=@('-p:RestoreSources='+([IO.Path]::GetFullPath($PackageSource))) }
    if ($role -eq 'FarmInventory') {
        & $DotnetPath build $project -c Release -o $package --nologo `
            '-p:EnableSharePointSom=true' "-p:SharePointSomReferencePath=$SharePointSomReferencePath" @restoreArguments
    } else {
        & $DotnetPath publish $project -c Release -r win-x64 --self-contained false -o $package --nologo @restoreArguments
    }
    if ($LASTEXITCODE -ne 0) { throw "Build failed: $role; partial output retained, not ready to install" }
    if ($role -eq 'WfeAgent') {
        & $DotnetPath publish (Join-Path $repo 'src\Monitoring.Diagnostics.Host\Monitoring.Diagnostics.Host.csproj') `
            -c Release -r win-x64 --self-contained false -o (Join-Path $package 'Diagnostics') --nologo @restoreArguments
        if ($LASTEXITCODE -ne 0) { throw 'Diagnostic helper publish failed' }
    }
    if ($role -eq 'Center') {
        $schemaDir=Join-Path $package 'schema'
        New-Item -ItemType Directory -Path $schemaDir -Force | Out-Null
        Copy-Item -LiteralPath (Join-Path $repo 'sql\68_process_activity.sql') -Destination $schemaDir
        Copy-Item -LiteralPath (Join-Path $repo 'sql\69_shared_agent_sql_login.sql') -Destination $schemaDir
        Push-Location (Join-Path $repo 'web')
        try { & npm.cmd run build; if ($LASTEXITCODE -ne 0) { throw 'Web build failed' } }
        finally { Pop-Location }
        $wwwroot=Join-Path $package 'wwwroot'
        New-Item -ItemType Directory -Path $wwwroot -Force | Out-Null
        # Demo fixtures are intentionally excluded from distributable Center
        # packages. Existing installations preserve explicitly configured web
        # paths during upgrades; production builds must not carry 200+ MiB of
        # test PDFs or intentionally broken sample files.
        $webSource=Join-Path $repo 'web\dist'
        $excludedSamples=@('samples','samples-broken','samples-large','samples-repaired','samples-styled') |
            ForEach-Object { Join-Path $webSource $_ }
        $robocopyArgs=@($webSource,$wwwroot,'/E','/R:1','/W:1','/NFL','/NDL','/NJH','/NJS','/NP','/XD') + $excludedSamples
        & robocopy @robocopyArgs | Out-Null
        if ($LASTEXITCODE -ge 8) { throw "Web package copy failed: $LASTEXITCODE" }
    }
    if ($IncludeConfigurationTemplates) {
        $template = if ($role -eq 'FarmInventory') {
            Join-Path $repo 'deploy\manual\FarmInventory.accesscollector.config.json'
        } else {
            Join-Path $repo ("deploy\manual\{0}.appsettings.json" -f $role)
        }
        if (-not (Test-Path -LiteralPath $template -PathType Leaf)) {
            throw "Manual configuration template is missing: $template"
        }
        $targetName = if ($role -eq 'FarmInventory') { 'accesscollector.config.json' } else { 'appsettings.json' }
        Copy-Item -LiteralPath $template -Destination (Join-Path $package $targetName)
    } else {
        # Do not distribute developer addresses, tokens, preview credentials or local archive paths.
        foreach ($config in @(Get-ChildItem -LiteralPath $package -File | Where-Object {
            $_.Name -like 'appsettings*.json' -or $_.Name -eq 'accesscollector.config.json' })) {
            $checked=Resolve-MonitoringChildPath $package $config.Name
            Remove-Item -LiteralPath $checked -Force
        }
    }
    & (Join-Path $PSScriptRoot 'New-MonitoringReleaseManifest.ps1') -PackageDir $package -Version $Version `
        -Runtime $(if ($role -eq 'FarmInventory') { 'net472-SOM' } else { 'net10.0-win-x64' }) `
        -SchemaVersion ([string]$schema.Maximum) -ChangeNotes 'Process observation, bounded method diagnostics and role-based deployment'
    $null=Test-MonitoringPackage $package $Version
}
$toolsDir=Join-Path $release 'tools'
New-Item -ItemType Directory -Path $toolsDir -Force | Out-Null
foreach ($name in @('Install-MonitoringRole.ps1','MonitoringRelease.Common.ps1','Deploy-CenterApiIis.ps1',
    'Rollback-CenterApi.ps1','Install-AccessCollectorTask.ps1','Get-MonitoringDeploymentInventory.ps1',
    'New-MonitoringReleaseManifest.ps1','New-MonitoringConfiguration.ps1','MonitoringRelease.Roles.ps1',
    'Test-MonitoringRelease.ps1','Deploy-Monitoring.ps1','Install-MonitoringPackage.ps1',
    'New-MonitoringEnvironment.ps1','Initialize-MonitoringSecrets.ps1',
    'Initialize-MonitoringCenterIis.ps1','Provision-AgentNode.ps1',
    'Test-MonitoringPrerequisites.ps1','Initialize-MonitoringDatabase.ps1',
    'Install-MonitoringRuntimePrerequisites.ps1',
    'Disable-MonitoringCenterAutoMigrate.ps1',
    'Test-MonitoringConfiguration.ps1')) {
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot $name) -Destination $toolsDir
}
Copy-Item -LiteralPath (Join-Path $repo 'deploy\environment.input.example.json') `
    -Destination (Join-Path $release 'environment.input.example.json')
Copy-Item -LiteralPath (Join-Path $repo 'deploy\environment.input.filled-example.json') `
    -Destination (Join-Path $release 'environment.input.filled-example.json')
Copy-Item -LiteralPath (Join-Path $repo 'deploy\environment.input.two-node-example.json') `
    -Destination (Join-Path $release 'environment.input.two-node-example.json')
Copy-Item -LiteralPath (Join-Path $repo 'deploy\deployment-secrets.example.json') `
    -Destination (Join-Path $release 'deployment-secrets.example.json')
$deliveryDocs = Join-Path $repo 'docs\空环境部署包-2026.10.22'
Copy-Item -LiteralPath (Join-Path $deliveryDocs 'README-先看这里.md') `
    -Destination (Join-Path $release 'README-FRESH-INSTALL.md')
Copy-Item -LiteralPath (Join-Path $deliveryDocs 'README-先看这里.md') `
    -Destination (Join-Path $release 'README-先看这里.md')
$releaseDocs = Join-Path $release 'docs'
New-Item -ItemType Directory -Path $releaseDocs -Force | Out-Null
Get-ChildItem -LiteralPath $deliveryDocs -Filter '*.md' -File |
    Where-Object Name -ne 'README-先看这里.md' |
    Copy-Item -Destination $releaseDocs
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Deploy-Monitoring.ps1') -Destination $release
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Install-MonitoringPackage.ps1') -Destination $release
Convert-MonitoringPowerShellScriptsToUtf8Bom -Root $release
$build=[ordered]@{ version=$Version; schemaVersion=[int]$schema.Maximum; roles=@($Roles | Select-Object -Unique);
    completedUtc=[DateTime]::UtcNow.ToString('o'); environmentConfigurationIncluded=[bool]$IncludeConfigurationTemplates }
$build | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $release 'release.json') -Encoding UTF8
$archive=New-MonitoringReleaseArchive -ReleaseDir $release -ArchivePath (Join-Path $OutputParent ($Version+'.zip'))
$bootstrap=Join-Path $OutputParent ($Version+'-install.ps1')
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Install-MonitoringPackage.ps1') -Destination $bootstrap
Write-Host ("Release archive: {0} ({1:N1} MiB) SHA256={2}" -f $archive.path, ($archive.bytes/1MB), $archive.sha256)
Write-Host "Release installer: $bootstrap"
Write-Host "Release built and package hashes verified: $release"
