[CmdletBinding()]
param(
    [string]$InstallDir = "",
    [string]$ConfigPath = ""
)

$ErrorActionPreference = "Stop"
. (Join-Path $PSScriptRoot "DocPreview.Deploy.Common.ps1")

if ([string]::IsNullOrWhiteSpace($InstallDir)) {
    $InstallDir = Split-Path -Parent $PSScriptRoot
}
if ([string]::IsNullOrWhiteSpace($ConfigPath)) {
    $ConfigPath = Join-Path $InstallDir "config\docpreview.json"
}

$paths = Get-DocPreviewPaths -InstallDir $InstallDir
$config = Read-DocPreviewJson -Path $ConfigPath
$secrets = Read-DocPreviewJson -Path $paths.SecretsFile

$exe = Join-Path $paths.App "docpreview-gateway.exe"
$webRoot = Join-Path $paths.App "web"
$assetsRoot = Join-Path $paths.App "assets"
$fastViewRoot = Join-Path $paths.App "fast-view"

foreach ($required in @($exe, (Join-Path $webRoot "editor.html"), $assetsRoot, (Join-Path $fastViewRoot "viewer.html"))) {
    if (-not (Test-Path -LiteralPath $required)) {
        throw "部署包不完整，缺少: $required"
    }
}

foreach ($directory in @($paths.Temp, $paths.Audit, $paths.Logs)) {
    if (-not (Test-Path -LiteralPath $directory)) {
        New-Item -ItemType Directory -Path $directory -Force | Out-Null
    }
}

$apiKey = [string]$secrets.apiKey
$sessionHeaderKey = [string]$secrets.sessionHeaderKey
if ([string]::IsNullOrWhiteSpace($apiKey) -or [string]::IsNullOrWhiteSpace($sessionHeaderKey)) {
    throw "密钥文件不完整: $($paths.SecretsFile)"
}

$allowedHosts = @($config.security.allowedHosts)
$env:DOCPREVIEW_BIND = [string]$config.service.bind
$env:DOCPREVIEW_API_KEYS = "$apiKey=$([string]$config.security.caller)"
$env:DOCPREVIEW_ALLOWED_HOSTS = $allowedHosts -join ","
$env:DOCPREVIEW_MAX_BYTES = [string]$config.documents.maxBytes
$env:DOCPREVIEW_EDIT_ENABLED = ([bool]$config.documents.editEnabled).ToString().ToLowerInvariant()
$env:DOCPREVIEW_WEB_ROOT = $webRoot
$env:DOCPREVIEW_ASSETS_ROOT = $assetsRoot
$env:DOCPREVIEW_FAST_VIEW_ROOT = $fastViewRoot
$env:DOCPREVIEW_TEMP_ROOT = $paths.Temp
$env:DOCPREVIEW_AUDIT_PATH = $paths.Audit
$env:DOCPREVIEW_SESSION_DB = Join-Path $paths.Data "sessions.sqlite3"
$env:DOCPREVIEW_SESSION_HEADER_KEY = $sessionHeaderKey
$env:DOCPREVIEW_AI_ENABLED = ([bool]$config.ai.enabled).ToString().ToLowerInvariant()
$env:DOCPREVIEW_AI_PROVIDER = [string]$config.ai.provider
$env:DOCPREVIEW_AI_BASE_URL = [string]$config.ai.baseUrl
$env:DOCPREVIEW_AI_MODEL = [string]$config.ai.model
$env:DOCPREVIEW_AI_DSH_NODE = [string]$config.ai.dshNode
$env:DOCPREVIEW_AI_DSH_ENTRY = [Environment]::ExpandEnvironmentVariables([string]$config.ai.dshEntry)
$env:DOCPREVIEW_AI_DSH_ACTION_PATCH = Join-Path $paths.App "config\dsh-office-actions.patch.yml"
$env:DOCPREVIEW_AI_DSH_SDK_STREAM_PATCH = Join-Path $paths.App "config\dsh-text-stream.patch.yml"
$env:DOCPREVIEW_AI_DSH_SDK_STREAM_PLUGIN = Join-Path $paths.App "sdk\dms-llm-text-stream.mjs"

$aiApiKey = [string]$secrets.aiApiKey
if (-not [string]::IsNullOrWhiteSpace($aiApiKey)) {
    $env:DOCPREVIEW_AI_API_KEY = $aiApiKey
}
else {
    Remove-Item Env:DOCPREVIEW_AI_API_KEY -ErrorAction SilentlyContinue
}

$stdout = Join-Path $paths.Logs "gateway.stdout.log"
$stderr = Join-Path $paths.Logs "gateway.stderr.log"
foreach ($log in @($stdout, $stderr)) {
    if ((Test-Path -LiteralPath $log) -and (Get-Item -LiteralPath $log).Length -gt 10MB) {
        Move-Item -LiteralPath $log -Destination "$log.1" -Force
    }
}

$gateway = Start-Process `
    -FilePath $exe `
    -WorkingDirectory $paths.App `
    -WindowStyle Hidden `
    -RedirectStandardOutput $stdout `
    -RedirectStandardError $stderr `
    -PassThru

$gateway.WaitForExit()
exit $gateway.ExitCode
