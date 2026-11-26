[CmdletBinding()]
param(
    [string]$InstallDir = "C:\WebApps\DocPreview",
    [string]$Bind = "",
    [string]$PublicBaseUrl = "",
    [string]$Caller = "",
    [string[]]$AllowedHosts,
    [ValidateSet("leave", "enabled", "disabled")][string]$Edit = "leave",
    [ValidateSet("leave", "enabled", "disabled")][string]$Ai = "leave",
    [ValidateSet("dsh", "ollama")][string]$AiProvider = "dsh",
    [string]$AiBaseUrl = "",
    [string]$AiModel = "",
    [string]$AiApiKey = "",
    [string]$ApiKey = "",
    [switch]$RotateApiKey,
    [switch]$ClearAiApiKey,
    [string]$CenterAppSettingsPath = "",
    [string]$CenterPublicBaseUrl = "",
    [switch]$ShowApiKey,
    [switch]$NoRestart
)

$ErrorActionPreference = "Stop"
. (Join-Path $PSScriptRoot "DocPreview.Deploy.Common.ps1")

$keySourceCount = 0
if ($RotateApiKey) {
    $keySourceCount++
}
if (-not [string]::IsNullOrWhiteSpace($ApiKey)) {
    $keySourceCount++
}
if ($keySourceCount -gt 1) {
    throw "RotateApiKey 与 ApiKey 只能选择一种。"
}

$identity = [System.Security.Principal.WindowsIdentity]::GetCurrent()
$principal = [System.Security.Principal.WindowsPrincipal]::new($identity)
if (-not $principal.IsInRole([System.Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw "请以管理员身份运行此配置脚本。"
}

$paths = Get-DocPreviewPaths -InstallDir $InstallDir
$config = Read-DocPreviewJson -Path $paths.ConfigFile
$secrets = Read-DocPreviewJson -Path $paths.SecretsFile
$taskName = Get-DocPreviewTaskName -Config $config

if (-not [string]::IsNullOrWhiteSpace($Bind)) {
    $config.service.bind = $Bind
}
if (-not [string]::IsNullOrWhiteSpace($PublicBaseUrl)) {
    $config.service.publicBaseUrl = $PublicBaseUrl.TrimEnd("/")
}
if (-not [string]::IsNullOrWhiteSpace($Caller)) {
    $config.security.caller = $Caller
}
if ($PSBoundParameters.ContainsKey("AllowedHosts")) {
    $config.security.allowedHosts = @($AllowedHosts)
}
if ($Edit -eq "enabled") {
    $config.documents.editEnabled = $true
}
elseif ($Edit -eq "disabled") {
    $config.documents.editEnabled = $false
}
if ($Ai -eq "enabled") {
    $config.ai.enabled = $true
}
elseif ($Ai -eq "disabled") {
    $config.ai.enabled = $false
}
if ($PSBoundParameters.ContainsKey("AiProvider")) {
    $config.ai.provider = $AiProvider
}
if (-not [string]::IsNullOrWhiteSpace($AiBaseUrl)) {
    $config.ai.baseUrl = $AiBaseUrl.TrimEnd("/")
}
if (-not [string]::IsNullOrWhiteSpace($AiModel)) {
    $config.ai.model = $AiModel
}

if ($RotateApiKey) {
    $secrets.apiKey = New-DocPreviewSecret
}
elseif (-not [string]::IsNullOrWhiteSpace($ApiKey)) {
    $secrets.apiKey = $ApiKey
}
if ($ClearAiApiKey) {
    $secrets.aiApiKey = ""
}
elseif (-not [string]::IsNullOrWhiteSpace($AiApiKey)) {
    $secrets.aiApiKey = $AiApiKey
}

Write-DocPreviewJson -Path $paths.ConfigFile -Value $config
Write-DocPreviewJson -Path $paths.SecretsFile -Value $secrets
Set-Content -LiteralPath $paths.ApiKeyFile -Value ([string]$secrets.apiKey) -Encoding ASCII -NoNewline
Protect-DocPreviewSecrets -Path $paths.Secrets

if (-not [string]::IsNullOrWhiteSpace($CenterAppSettingsPath)) {
    $backup = Update-DocPreviewCenterSettings `
        -Path $CenterAppSettingsPath `
        -ServiceBaseUrl ([string]$config.service.publicBaseUrl) `
        -ApiKey ([string]$secrets.apiKey) `
        -EditEnabled ([bool]$config.documents.editEnabled) `
        -CenterPublicBaseUrl $CenterPublicBaseUrl
    Write-Host "中心配置已更新，备份: $backup"
}

if (-not $NoRestart) {
    Stop-DocPreviewGateway -InstallDir $paths.Root -TaskName $taskName
    Start-ScheduledTask -TaskName $taskName

    $bindText = [string]$config.service.bind
    $port = [int]($bindText.Substring($bindText.LastIndexOf(":") + 1))
    $healthUrl = "http://127.0.0.1:$port/health"
    $ready = $false
    for ($i = 0; $i -lt 30; $i++) {
        Start-Sleep -Seconds 1
        try {
            $response = Invoke-WebRequest -Uri $healthUrl -UseBasicParsing -TimeoutSec 2
            if ($response.StatusCode -eq 200) {
                $ready = $true
                break
            }
        }
        catch {
        }
    }
    if (-not $ready) {
        throw "配置已保存，但服务健康检查失败。查看日志: $($paths.Logs)"
    }
}

Write-Host "配置已保存: $($paths.ConfigFile)"
Write-Host "API Key 文件: $($paths.ApiKeyFile)"
if ($ShowApiKey) {
    Write-Host "API Key: $([string]$secrets.apiKey)"
}
