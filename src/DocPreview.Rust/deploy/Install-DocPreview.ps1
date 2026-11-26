[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$Source,
    [string]$InstallDir = "C:\WebApps\DocPreview",
    [string]$Bind = "0.0.0.0:8090",
    [string]$PublicBaseUrl = "http://localhost:8090",
    [string]$Caller = "archive",
    [string[]]$AllowedHosts = @("localhost", "127.0.0.1", "::1"),
    [string]$ApiKey = "",
    [switch]$RotateApiKey,
    [switch]$DisableEdit,
    [string]$CenterAppSettingsPath = "",
    [string]$CenterPublicBaseUrl = "",
    [switch]$OpenFirewallPort,
    [switch]$ShowApiKey,
    [switch]$NoStart
)

$ErrorActionPreference = "Stop"
. (Join-Path $PSScriptRoot "DocPreview.Deploy.Common.ps1")

$identity = [System.Security.Principal.WindowsIdentity]::GetCurrent()
$principal = [System.Security.Principal.WindowsPrincipal]::new($identity)
if (-not $principal.IsInRole([System.Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw "请以管理员身份运行此安装脚本。"
}

$extractRoot = ""
try {
    $resolvedSource = (Resolve-Path -LiteralPath $Source).Path
    if (Test-Path -LiteralPath $resolvedSource -PathType Leaf) {
        if ([System.IO.Path]::GetExtension($resolvedSource) -ne ".zip") {
            throw "Source 必须是部署目录或 .zip 包: $resolvedSource"
        }
        $extractRoot = Join-Path ([System.IO.Path]::GetTempPath()) ("docpreview-install-" + [guid]::NewGuid().ToString("N"))
        Expand-Archive -LiteralPath $resolvedSource -DestinationPath $extractRoot
        $packageRoot = Get-ChildItem -LiteralPath $extractRoot -Directory |
            Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName "app\docpreview-gateway.exe") } |
            Select-Object -First 1
        if (-not $packageRoot) {
            throw "压缩包中没有找到 app\docpreview-gateway.exe"
        }
        $packageRootPath = $packageRoot.FullName
    }
    else {
        $packageRootPath = if (Test-Path -LiteralPath (Join-Path $resolvedSource "app\docpreview-gateway.exe")) {
            $resolvedSource
        }
        else {
            $child = Get-ChildItem -LiteralPath $resolvedSource -Directory |
                Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName "app\docpreview-gateway.exe") } |
                Select-Object -First 1
            if (-not $child) {
                throw "部署目录中没有找到 app\docpreview-gateway.exe"
            }
            $child.FullName
        }
    }

    $paths = Get-DocPreviewPaths -InstallDir $InstallDir
    foreach ($directory in @($paths.Root, $paths.Config, $paths.Secrets, $paths.Data, $paths.Temp, $paths.Audit, $paths.Logs)) {
        if (-not (Test-Path -LiteralPath $directory)) {
            New-Item -ItemType Directory -Path $directory -Force | Out-Null
        }
    }

    $existingTaskName = "DocPreview-Gateway"
    if (Test-Path -LiteralPath $paths.ConfigFile) {
        $existingConfig = Read-DocPreviewJson -Path $paths.ConfigFile
        $existingTaskName = Get-DocPreviewTaskName -Config $existingConfig
    }
    Stop-DocPreviewGateway -InstallDir $paths.Root -TaskName $existingTaskName

    Write-Host "1/5 复制运行文件..."
    $stage = Join-Path $paths.Root (".app-staging-" + [guid]::NewGuid().ToString("N"))
    New-Item -ItemType Directory -Path $stage -Force | Out-Null
    try {
        Copy-Item -Path (Join-Path $packageRootPath "app\*") -Destination $stage -Recurse -Force
        if (-not (Test-Path -LiteralPath (Join-Path $stage "docpreview-gateway.exe"))) {
            throw "复制后的运行目录缺少 docpreview-gateway.exe"
        }

        $backup = ""
        if (Test-Path -LiteralPath $paths.App) {
            $backup = Join-Path $paths.Root ("app.bak-" + (Get-Date -Format "yyyyMMdd-HHmmssfff"))
            Move-Item -LiteralPath $paths.App -Destination $backup
        }
        try {
            Move-Item -LiteralPath $stage -Destination $paths.App
        }
        catch {
            if ($backup -and (Test-Path -LiteralPath $backup)) {
                Move-Item -LiteralPath $backup -Destination $paths.App
            }
            throw
        }
    }
    finally {
        if (Test-Path -LiteralPath $stage) {
            Remove-Item -LiteralPath $stage -Recurse -Force
        }
    }

    $deployTarget = Join-Path $paths.Root "deploy"
    if (-not (Test-Path -LiteralPath $deployTarget)) {
        New-Item -ItemType Directory -Path $deployTarget -Force | Out-Null
    }
    if (Test-Path -LiteralPath (Join-Path $packageRootPath "deploy")) {
        Copy-Item -Path (Join-Path $packageRootPath "deploy\*") -Destination $deployTarget -Recurse -Force
    }
    foreach ($file in @("README.md", "version.json")) {
        $sourceFile = Join-Path $packageRootPath $file
        if (Test-Path -LiteralPath $sourceFile) {
            Copy-Item -LiteralPath $sourceFile -Destination $paths.Root -Force
        }
    }
    if (Test-Path -LiteralPath (Join-Path $packageRootPath "licenses")) {
        $licenseTarget = Join-Path $paths.Root "licenses"
        if (-not (Test-Path -LiteralPath $licenseTarget)) {
            New-Item -ItemType Directory -Path $licenseTarget -Force | Out-Null
        }
        Copy-Item -Path (Join-Path $packageRootPath "licenses\*") -Destination $licenseTarget -Recurse -Force
    }

    Write-Host "2/5 初始化配置与密钥..."
    if (-not (Test-Path -LiteralPath $paths.ConfigFile)) {
        $config = New-DocPreviewConfiguration `
            -Bind $Bind `
            -PublicBaseUrl $PublicBaseUrl `
            -Caller $Caller `
            -AllowedHosts $AllowedHosts `
            -EditEnabled (-not $DisableEdit)
        Write-DocPreviewJson -Path $paths.ConfigFile -Value $config
    }
    else {
        $config = Read-DocPreviewJson -Path $paths.ConfigFile
    }

    if (-not (Test-Path -LiteralPath $paths.SecretsFile)) {
        $initialApiKey = if ([string]::IsNullOrWhiteSpace($ApiKey)) { New-DocPreviewSecret } else { $ApiKey }
        $secrets = [ordered]@{
            apiKey = $initialApiKey
            sessionHeaderKey = New-DocPreviewSecret
            aiApiKey = ""
        }
        Write-DocPreviewJson -Path $paths.SecretsFile -Value $secrets
        Set-Content -LiteralPath $paths.ApiKeyFile -Value $initialApiKey -Encoding ASCII -NoNewline
    }
    elseif ($RotateApiKey -or -not [string]::IsNullOrWhiteSpace($ApiKey)) {
        $secrets = Read-DocPreviewJson -Path $paths.SecretsFile
        $secrets.apiKey = if ($RotateApiKey) { New-DocPreviewSecret } else { $ApiKey }
        Write-DocPreviewJson -Path $paths.SecretsFile -Value $secrets
        Set-Content -LiteralPath $paths.ApiKeyFile -Value $secrets.apiKey -Encoding ASCII -NoNewline
    }
    else {
        $secrets = Read-DocPreviewJson -Path $paths.SecretsFile
    }
    Protect-DocPreviewSecrets -Path $paths.Secrets

    $taskName = Get-DocPreviewTaskName -Config $config
    $runScript = Join-Path $deployTarget "Run-DocPreview.ps1"
    $arguments = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File `"$runScript`" -InstallDir `"$($paths.Root)`" -ConfigPath `"$($paths.ConfigFile)`""
    $action = New-ScheduledTaskAction `
        -Execute (Join-Path $env:SystemRoot "System32\WindowsPowerShell\v1.0\powershell.exe") `
        -Argument $arguments `
        -WorkingDirectory $paths.Root
    $trigger = New-ScheduledTaskTrigger -AtStartup
    $settings = New-ScheduledTaskSettingsSet `
        -StartWhenAvailable `
        -ExecutionTimeLimit ([TimeSpan]::Zero) `
        -RestartCount 3 `
        -RestartInterval (New-TimeSpan -Minutes 1)
    $taskPrincipal = New-ScheduledTaskPrincipal -UserId "SYSTEM" -LogonType ServiceAccount -RunLevel Highest

    Write-Host "3/5 注册开机任务..."
    Register-ScheduledTask `
        -TaskName $taskName `
        -Action $action `
        -Trigger $trigger `
        -Settings $settings `
        -Principal $taskPrincipal `
        -Description "DocPreview standalone document preview and editing gateway" `
        -Force | Out-Null

    $bindText = [string]$config.service.bind
    $port = [int]($bindText.Substring($bindText.LastIndexOf(":") + 1))
    if ($OpenFirewallPort) {
        $ruleName = "DocPreview TCP $port"
        Get-NetFirewallRule -DisplayName $ruleName -ErrorAction SilentlyContinue | Remove-NetFirewallRule
        New-NetFirewallRule -DisplayName $ruleName -Direction Inbound -Action Allow -Protocol TCP -LocalPort $port | Out-Null
    }

    Write-Host "4/5 启动服务..."
    if (-not $NoStart) {
        Start-ScheduledTask -TaskName $taskName
    }

    Write-Host "5/5 配置调用方..."
    if (-not [string]::IsNullOrWhiteSpace($CenterAppSettingsPath)) {
        $backup = Update-DocPreviewCenterSettings `
            -Path $CenterAppSettingsPath `
            -ServiceBaseUrl ([string]$config.service.publicBaseUrl) `
            -ApiKey ([string]$secrets.apiKey) `
            -EditEnabled ([bool]$config.documents.editEnabled) `
            -CenterPublicBaseUrl $CenterPublicBaseUrl
        Write-Host "中心配置已更新，备份: $backup"
    }

    if (-not $NoStart) {
        $localUrl = "http://127.0.0.1:$port/health"
        $ready = $false
        for ($i = 0; $i -lt 30; $i++) {
            Start-Sleep -Seconds 1
            try {
                $response = Invoke-WebRequest -Uri $localUrl -UseBasicParsing -TimeoutSec 2
                if ($response.StatusCode -eq 200) {
                    $ready = $true
                    break
                }
            }
            catch {
            }
        }
        if (-not $ready) {
            throw "服务已注册，但健康检查失败。查看日志: $($paths.Logs)"
        }
    }

    Write-Host "安装完成。"
    Write-Host "安装目录: $($paths.Root)"
    Write-Host "配置文件: $($paths.ConfigFile)"
    Write-Host "API Key 文件: $($paths.ApiKeyFile)"
    Write-Host "任务名称: $taskName"
    if ($ShowApiKey) {
        Write-Host "API Key: $([string]$secrets.apiKey)"
    }
}
finally {
    if ($extractRoot -and (Test-Path -LiteralPath $extractRoot)) {
        $resolvedExtract = (Resolve-Path -LiteralPath $extractRoot).Path
        $tempRoot = [System.IO.Path]::GetFullPath([System.IO.Path]::GetTempPath())
        if ($resolvedExtract.StartsWith($tempRoot, [System.StringComparison]::OrdinalIgnoreCase) -and
            (Split-Path -Leaf $resolvedExtract).StartsWith("docpreview-install-")) {
            Remove-Item -LiteralPath $resolvedExtract -Recurse -Force
        }
    }
}
