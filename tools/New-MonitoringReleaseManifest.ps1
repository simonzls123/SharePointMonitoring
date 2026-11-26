<#
.SYNOPSIS
为一个发布目录生成可审计 manifest：版本、运行时、schema 版本、SHA256 和变更说明。
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$PackageDir,
    [Parameter(Mandatory = $true)][string]$Version,
    [string]$Runtime = 'net10.0',
    [Parameter(Mandatory = $true)][string]$SchemaVersion,
    [string]$ChangeNotes = ''
)
$ErrorActionPreference = 'Stop'
if (-not (Test-Path -LiteralPath $PackageDir)) { throw "发布目录不存在：$PackageDir" }
$resolved = Resolve-Path -LiteralPath $PackageDir
if ($resolved.Provider.Name -ne 'FileSystem') { throw 'Release package must use a filesystem path' }
$root = $resolved.ProviderPath
if ($root.Length -gt [IO.Path]::GetPathRoot($root).Length) { $root = $root.TrimEnd('\','/') }
$files = @(Get-ChildItem -LiteralPath $root -File -Recurse |
    Where-Object { $_.Name -ne 'manifest.json' -or $_.DirectoryName -ne $root } |
    Sort-Object FullName |
    ForEach-Object {
        [pscustomobject]@{
            path = $_.FullName.Substring($root.Length).TrimStart('\')
            bytes = $_.Length
            sha256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
        }
    })
$manifest = [ordered]@{
    packageName = Split-Path -Leaf $root
    version = $Version
    runtime = $Runtime
    schemaVersion = $SchemaVersion
    builtUtc = [DateTime]::UtcNow.ToString('o')
    changeNotes = $ChangeNotes
    fileCount = @($files).Count
    files = $files
}
$json = $manifest | ConvertTo-Json -Depth 6
[System.IO.File]::WriteAllText((Join-Path $root 'manifest.json'), $json, (New-Object System.Text.UTF8Encoding($false)))
Write-Host "manifest.json 已生成：$(@($files).Count + 1) 个文件，version=$Version schema=$SchemaVersion"
