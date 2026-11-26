$ErrorActionPreference = "Stop"

function New-DocPreviewSecret {
    param([int]$ByteLength = 32)

    $bytes = [byte[]]::new($ByteLength)
    $rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
    try {
        $rng.GetBytes($bytes)
    }
    finally {
        $rng.Dispose()
    }

    return [Convert]::ToBase64String($bytes).TrimEnd("=").Replace("+", "-").Replace("/", "_")
}

function Read-DocPreviewJson {
    param([Parameter(Mandatory = $true)][string]$Path)

    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) {
        throw "配置文件不存在: $Path"
    }

    return Get-Content -LiteralPath $Path -Raw -Encoding UTF8 | ConvertFrom-Json
}

function Write-DocPreviewJson {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter(Mandatory = $true)]$Value
    )

    $parent = Split-Path -Parent $Path
    if (-not (Test-Path -LiteralPath $parent -PathType Container)) {
        New-Item -ItemType Directory -Path $parent -Force | Out-Null
    }

    $temp = "$Path.$PID.tmp"
    $Value | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath $temp -Encoding UTF8
    Move-Item -LiteralPath $temp -Destination $Path -Force
}

function Get-DocPreviewPaths {
    param([Parameter(Mandatory = $true)][string]$InstallDir)

    $root = [System.IO.Path]::GetFullPath($InstallDir).TrimEnd("\", "/")
    return [pscustomobject]@{
        Root = $root
        App = Join-Path $root "app"
        Config = Join-Path $root "config"
        ConfigFile = Join-Path $root "config\docpreview.json"
        Secrets = Join-Path $root "secrets"
        SecretsFile = Join-Path $root "secrets\secrets.json"
        ApiKeyFile = Join-Path $root "secrets\api-key.txt"
        Data = Join-Path $root "data"
        Temp = Join-Path $root "data\temp"
        Audit = Join-Path $root "data\audit"
        Logs = Join-Path $root "logs"
    }
}

function Protect-DocPreviewSecrets {
    param([Parameter(Mandatory = $true)][string]$Path)

    $resolved = (Resolve-Path -LiteralPath $Path).Path
    $systemSid = "*S-1-5-18:(OI)(CI)F"
    $adminSid = "*S-1-5-32-544:(OI)(CI)F"
    & icacls.exe $resolved /inheritance:r /grant:r $systemSid $adminSid | Out-Null
    if ($LASTEXITCODE -ne 0) {
        throw "无法限制密钥目录 ACL: $resolved"
    }
}

function New-DocPreviewConfiguration {
    param(
        [string]$Bind = "127.0.0.1:8090",
        [string]$PublicBaseUrl = "http://127.0.0.1:8090",
        [string]$Caller = "archive",
        [string[]]$AllowedHosts = @("localhost", "127.0.0.1", "::1"),
        [bool]$EditEnabled = $true,
        [long]$MaxBytes = 314572800
    )

    return [ordered]@{
        version = 1
        service = [ordered]@{
            taskName = "DocPreview-Gateway"
            bind = $Bind
            publicBaseUrl = $PublicBaseUrl
        }
        security = [ordered]@{
            caller = $Caller
            allowedHosts = @($AllowedHosts)
        }
        documents = [ordered]@{
            editEnabled = $EditEnabled
            maxBytes = $MaxBytes
        }
        ai = [ordered]@{
            enabled = $false
            provider = "dsh"
            baseUrl = "http://127.0.0.1:11434"
            model = "deepseek-v4-flash"
            dshNode = "node"
            dshEntry = "%APPDATA%\npm\node_modules\@deepseek-ai\dsh\lib\bin.js"
        }
    }
}

function Get-DocPreviewTaskName {
    param(
        [Parameter(Mandatory = $true)]$Config,
        [string]$Default = "DocPreview-Gateway"
    )

    if ($Config.service -and $Config.service.taskName) {
        return [string]$Config.service.taskName
    }
    return $Default
}

function Stop-DocPreviewGateway {
    param(
        [Parameter(Mandatory = $true)][string]$InstallDir,
        [string]$TaskName = "DocPreview-Gateway"
    )

    $task = Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
    if ($task -and $task.State -eq "Running") {
        Stop-ScheduledTask -TaskName $TaskName
    }

    $exeRoot = Join-Path ([System.IO.Path]::GetFullPath($InstallDir)) "app"
    Get-CimInstance Win32_Process -Filter "Name='docpreview-gateway.exe'" -ErrorAction SilentlyContinue |
        ForEach-Object {
            $processPath = [string]$_.ExecutablePath
            if ($processPath -and $processPath.StartsWith($exeRoot, [System.StringComparison]::OrdinalIgnoreCase)) {
                Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue
            }
        }
}

function Update-DocPreviewCenterSettings {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter(Mandatory = $true)][string]$ServiceBaseUrl,
        [Parameter(Mandatory = $true)][string]$ApiKey,
        [bool]$EditEnabled = $true,
        [string]$CenterPublicBaseUrl = ""
    )

    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) {
        throw "中心 appsettings 不存在: $Path"
    }

    $config = Get-Content -LiteralPath $Path -Raw -Encoding UTF8 | ConvertFrom-Json
    if (-not $config.PSObject.Properties["DocPreview"]) {
        $config | Add-Member -NotePropertyName "DocPreview" -NotePropertyValue ([pscustomobject]@{})
    }

    $docPreview = $config.DocPreview
    $values = [ordered]@{
        Enabled = $true
        BaseUrl = $ServiceBaseUrl.TrimEnd("/")
        ApiKey = $ApiKey
        EditEnabled = $EditEnabled
    }
    if (-not [string]::IsNullOrWhiteSpace($CenterPublicBaseUrl)) {
        $values.PublicBaseUrl = $CenterPublicBaseUrl.TrimEnd("/")
    }

    foreach ($name in $values.Keys) {
        if ($docPreview.PSObject.Properties[$name]) {
            $docPreview.$name = $values[$name]
        }
        else {
            $docPreview | Add-Member -NotePropertyName $name -NotePropertyValue $values[$name]
        }
    }

    $backup = "$Path.bak-$(Get-Date -Format 'yyyyMMdd-HHmmss')"
    Copy-Item -LiteralPath $Path -Destination $backup
    Write-DocPreviewJson -Path $Path -Value $config
    return $backup
}
