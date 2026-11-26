# Shared, side-effect-free release validation. Compatible with Windows PowerShell 5.1.
function ConvertTo-MonitoringMap($Value) {
    if ($null -eq $Value) { return $null }
    if ($Value -is [System.Collections.IDictionary]) {
        $result=@{}; foreach ($key in $Value.Keys) { $result[$key]=ConvertTo-MonitoringMap $Value[$key] }; return $result
    }
    if ($Value.GetType() -eq [System.Management.Automation.PSCustomObject]) {
        $result=@{}; foreach ($p in $Value.PSObject.Properties) { $result[$p.Name]=ConvertTo-MonitoringMap $p.Value }; return $result
    }
    if ($Value -is [array]) { return ,@($Value | ForEach-Object { ConvertTo-MonitoringMap $_ }) }
    return $Value
}

function Get-MonitoringSecretValueFromObject($Value, [string[]]$Segments, [int]$Index = 0) {
    if ($null -eq $Value -or $Index -ge $Segments.Count) { return $Value }
    $segment = $Segments[$Index]
    if ($Value -is [System.Collections.IDictionary]) {
        if (-not $Value.Contains($segment)) { return $null }
        return Get-MonitoringSecretValueFromObject $Value[$segment] $Segments ($Index + 1)
    }
    if ($Value -is [System.Management.Automation.PSCustomObject]) {
        $property = $Value.PSObject.Properties[$segment]
        if (-not $property) { return $null }
        return Get-MonitoringSecretValueFromObject $property.Value $Segments ($Index + 1)
    }
    return $null
}

function Resolve-MonitoringSecretValue {
    param(
        [string]$SecretsPath,
        [string]$Name,
        [string]$Fallback,
        [switch]$Required
    )
    if ([string]::IsNullOrWhiteSpace($Name)) { return $Fallback }

    if (-not [string]::IsNullOrWhiteSpace($SecretsPath) -and
        (Test-Path -LiteralPath $SecretsPath -PathType Leaf)) {
        $secrets = Get-Content -LiteralPath $SecretsPath -Raw | ConvertFrom-Json
        $segments = @($Name.Split('.'))
        $value = Get-MonitoringSecretValueFromObject $secrets $segments
        if ($null -ne $value -and -not [string]::IsNullOrWhiteSpace([string]$value)) {
            return [string]$value
        }
    }

    # Legacy process-environment lookup remains for existing installations.
    $environmentValue = [Environment]::GetEnvironmentVariable($Name, 'Process')
    if (-not [string]::IsNullOrWhiteSpace($environmentValue)) {
        return $environmentValue
    }

    if ($Required) {
        $location = if ($SecretsPath) { " in '$SecretsPath'" } else { '' }
        throw "Secret '$Name' is missing$location"
    }
    return $Fallback
}

function Write-MonitoringPrivateJson {
    param([Parameter(Mandatory)][string]$Path,[Parameter(Mandatory)]$Value,[string[]]$ReadAccounts=@())
    $full=[IO.Path]::GetFullPath($Path)
    New-Item -ItemType Directory -Path (Split-Path -Parent $full) -Force | Out-Null
    $temp=$full+'.'+[guid]::NewGuid().ToString('N')+'.tmp'
    try {
        New-Item -ItemType File -Path $temp -ErrorAction Stop | Out-Null
        $acl=New-Object Security.AccessControl.FileSecurity
        $acl.SetAccessRuleProtection($true,$false)
        $current=[Security.Principal.WindowsIdentity]::GetCurrent().User
        foreach ($sid in @($current,(New-Object Security.Principal.SecurityIdentifier('S-1-5-18')),(New-Object Security.Principal.SecurityIdentifier('S-1-5-32-544')))) {
            $acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule($sid,'FullControl','Allow')))
        }
        foreach ($account in $ReadAccounts) {
            if ($account) { $acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule($account,'ReadAndExecute','Allow'))) }
        }
        Set-Acl -LiteralPath $temp -AclObject $acl
        [IO.File]::WriteAllText($temp,($Value | ConvertTo-Json -Depth 40),(New-Object Text.UTF8Encoding($false)))
        Move-Item -LiteralPath $temp -Destination $full -Force
    } finally { if (Test-Path -LiteralPath $temp) { Remove-Item -LiteralPath $temp -Force } }
}

function Resolve-MonitoringChildPath {
    param([Parameter(Mandatory)][string]$Root, [Parameter(Mandatory)][string]$RelativePath)
    if ([IO.Path]::IsPathRooted($RelativePath) -or $RelativePath -match '(^|[\\/])\.\.([\\/]|$)' -or
        $RelativePath.Contains(':')) { throw "Package path escapes root: $RelativePath" }
    $base = [IO.Path]::GetFullPath($Root).TrimEnd('\','/')
    $path = [IO.Path]::GetFullPath((Join-Path $base $RelativePath))
    if (-not $path.StartsWith($base + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Package path escapes root: $RelativePath"
    }
    return $path
}

function Test-MonitoringPackage {
    param([Parameter(Mandatory)][string]$PackageDir, [string]$ExpectedVersion)
    $resolved = Resolve-Path -LiteralPath $PackageDir -ErrorAction Stop
    if ($resolved.Provider.Name -ne 'FileSystem') { throw 'Release package must use a filesystem path' }
    $root = $resolved.ProviderPath
    if ($root.Length -gt [IO.Path]::GetPathRoot($root).Length) { $root = $root.TrimEnd('\','/') }
    $manifestFile = Join-Path $root 'manifest.json'
    $manifest = Get-Content -LiteralPath $manifestFile -Raw -ErrorAction Stop | ConvertFrom-Json
    if (-not $manifest.version -or @($manifest.files).Count -eq 0) { throw 'Empty or invalid release manifest' }
    if ($ExpectedVersion -and $manifest.version -ne $ExpectedVersion) { throw 'Package version does not match requested version' }
    $known = @{}
    foreach ($entry in @($manifest.files)) {
        $path = Resolve-MonitoringChildPath -Root $root -RelativePath $entry.path
        if ($known.ContainsKey($path)) { throw "Duplicate manifest path: $($entry.path)" }
        $known[$path] = $true
        $file = Get-Item -LiteralPath $path -ErrorAction Stop
        if ($file.PSIsContainer -or ($file.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "Package must contain ordinary files: $($entry.path)"
        }
        if ($file.Length -ne $entry.bytes -or
            (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ine $entry.sha256) {
            throw "Package integrity failed: $($entry.path)"
        }
    }
    foreach ($item in Get-ChildItem -LiteralPath $root -Recurse -Force) {
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Reparse point in package: $($item.Name)" }
        if (-not $item.PSIsContainer -and $item.FullName -ne $manifestFile -and -not $known.ContainsKey($item.FullName)) {
            throw "Unlisted file in package: $($item.Name)"
        }
    }
    return $manifest
}

function Test-MonitoringInstalledRelease {
    param(
        [Parameter(Mandatory)][string]$PackageDir,
        [Parameter(Mandatory)][string]$ReleaseDir
    )
    $manifest = Test-MonitoringPackage -PackageDir $PackageDir
    $resolved = Resolve-Path -LiteralPath $ReleaseDir -ErrorAction Stop
    if ($resolved.Provider.Name -ne 'FileSystem') {
        throw 'Installed release must use a filesystem path'
    }
    $releaseRoot = $resolved.ProviderPath
    if ($releaseRoot.Length -gt [IO.Path]::GetPathRoot($releaseRoot).Length) {
        $releaseRoot = $releaseRoot.TrimEnd('\','/')
    }
    foreach ($entry in @($manifest.files)) {
        $path = Resolve-MonitoringChildPath -Root $releaseRoot -RelativePath $entry.path
        $file = Get-Item -LiteralPath $path -ErrorAction Stop
        if ($file.PSIsContainer -or ($file.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "Installed release contains an unsafe package entry: $($entry.path)"
        }
        if ($file.Length -ne $entry.bytes -or
            (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ine $entry.sha256) {
            throw "Installed release no longer matches the package: $($entry.path)"
        }
    }
    return $manifest
}

function New-MonitoringReleaseArchive {
    param(
        [Parameter(Mandatory)][string]$ReleaseDir,
        [Parameter(Mandatory)][string]$ArchivePath
    )
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $release = Resolve-Path -LiteralPath $ReleaseDir -ErrorAction Stop
    if ($release.Provider.Name -ne 'FileSystem') { throw 'Release source must use a filesystem path' }
    $source = $release.ProviderPath
    $archive = [IO.Path]::GetFullPath($ArchivePath)
    if (Test-Path -LiteralPath $archive) { throw "Archive already exists: $archive" }
    $parent = Split-Path -Parent $archive
    New-Item -ItemType Directory -Path $parent -Force | Out-Null
    try {
        [IO.Compression.ZipFile]::CreateFromDirectory(
            $source, $archive, [IO.Compression.CompressionLevel]::Optimal, $false)
        $item = Get-Item -LiteralPath $archive -ErrorAction Stop
        $hash = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash.ToLowerInvariant()
        $sidecar = $archive + '.sha256'
        Set-Content -LiteralPath $sidecar -Value ($hash + '  ' + $item.Name) -Encoding ASCII
        return [pscustomobject]@{
            path = $archive
            sha256 = $hash
            bytes = $item.Length
            sidecar = $sidecar
        }
    } catch {
        if (Test-Path -LiteralPath $archive) { Remove-Item -LiteralPath $archive -Force }
        if (Test-Path -LiteralPath ($archive + '.sha256')) { Remove-Item -LiteralPath ($archive + '.sha256') -Force }
        throw
    }
}

function Expand-MonitoringReleaseArchive {
    param(
        [Parameter(Mandatory)][string]$ArchivePath,
        [Parameter(Mandatory)][string]$DestinationPath
    )
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = Resolve-Path -LiteralPath $ArchivePath -ErrorAction Stop
    if ($archive.Provider.Name -ne 'FileSystem') { throw 'Release archive must use a filesystem path' }
    $destination = [IO.Path]::GetFullPath($DestinationPath)
    if (Test-Path -LiteralPath $destination) { throw "Release destination already exists: $destination" }
    New-Item -ItemType Directory -Path $destination -Force | Out-Null
    try {
        [IO.Compression.ZipFile]::ExtractToDirectory($archive.ProviderPath, $destination)
        $releaseFile = Join-Path $destination 'release.json'
        if (-not (Test-Path -LiteralPath $releaseFile -PathType Leaf)) {
            throw 'Archive does not contain a release.json root file'
        }
        return [pscustomobject]@{
            path = $destination
            release = Get-Content -LiteralPath $releaseFile -Raw | ConvertFrom-Json
        }
    } catch {
        throw
    }
}

function Get-MonitoringServiceConfigurationDirectory {
    param([Parameter(Mandatory)][string]$ImagePath)
    # Only accept a quoted DLL/executable path; never evaluate service command text.
    $match = [regex]::Match($ImagePath, '(?i)"([^"]+\.dll)"(?:\s|$)')
    if (-not $match.Success) { $match = [regex]::Match($ImagePath, '^\s*"([^"]+\.exe)"(?:\s|$)') }
    if (-not $match.Success) { throw 'Service ImagePath cannot be parsed safely; supply ConfigPath explicitly' }
    return Split-Path -Parent $match.Groups[1].Value
}

function Copy-MonitoringConfiguration {
    param([Parameter(Mandatory)][string]$SourceDirectory, [Parameter(Mandatory)][string]$DestinationDirectory)
    $files = @(Get-ChildItem -LiteralPath $SourceDirectory -File -Filter 'appsettings*.json' -ErrorAction Stop)
    if ($files.Count -eq 0) { throw 'Existing service has no appsettings configuration; supply ConfigPath explicitly' }
    foreach ($file in $files) { Copy-Item -LiteralPath $file.FullName -Destination $DestinationDirectory -Force }
}

function Convert-MonitoringPowerShellScriptsToUtf8Bom {
    param([Parameter(Mandatory)][string]$Root)
    $resolved = Resolve-Path -LiteralPath $Root -ErrorAction Stop
    if ($resolved.Provider.Name -ne 'FileSystem') {
        throw 'Script root must use a filesystem path'
    }
    $strictUtf8 = New-Object Text.UTF8Encoding($false, $true)
    $utf8Bom = New-Object Text.UTF8Encoding($true)
    foreach ($file in Get-ChildItem -LiteralPath $resolved.ProviderPath -Recurse -File -Filter '*.ps1') {
        $text = [IO.File]::ReadAllText($file.FullName, $strictUtf8)
        [IO.File]::WriteAllText($file.FullName, $text, $utf8Bom)
    }
}
