[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$PackagePath,
    [int]$Port = 18090,
    [switch]$KeepArtifacts,
    [switch]$Force
)

$ErrorActionPreference = "Stop"
. (Join-Path $PSScriptRoot "DocPreview.Deploy.Common.ps1")

$root = (Resolve-Path -LiteralPath $PackagePath).Path
if (-not (Test-Path -LiteralPath (Join-Path $root "app\docpreview-gateway.exe"))) {
    throw "PackagePath 不是 DocPreview 独立部署目录: $root"
}
if ((Test-Path -LiteralPath (Join-Path $root "data\sessions.sqlite3")) -and -not $Force) {
    throw "检测到运行数据，拒绝在可能的生产目录上执行测试。需要时显式添加 -Force。"
}

$paths = Get-DocPreviewPaths -InstallDir $root
foreach ($directory in @($paths.Config, $paths.Secrets, $paths.Data, $paths.Temp, $paths.Audit, $paths.Logs)) {
    if (-not (Test-Path -LiteralPath $directory)) {
        New-Item -ItemType Directory -Path $directory -Force | Out-Null
    }
}

$config = New-DocPreviewConfiguration -Bind "127.0.0.1:$Port" -PublicBaseUrl "http://127.0.0.1:$Port"
Write-DocPreviewJson -Path $paths.ConfigFile -Value $config
Write-DocPreviewJson -Path $paths.SecretsFile -Value ([ordered]@{
    apiKey = New-DocPreviewSecret
    sessionHeaderKey = New-DocPreviewSecret
    aiApiKey = ""
})

$runner = $null
try {
    $runner = Start-Process `
        -FilePath (Join-Path $env:SystemRoot "System32\WindowsPowerShell\v1.0\powershell.exe") `
        -ArgumentList @(
            "-NoProfile",
            "-ExecutionPolicy", "Bypass",
            "-File", (Join-Path $root "deploy\Run-DocPreview.ps1"),
            "-InstallDir", $root,
            "-ConfigPath", $paths.ConfigFile
        ) `
        -WindowStyle Hidden `
        -PassThru

    $health = $null
    for ($i = 0; $i -lt 30; $i++) {
        Start-Sleep -Seconds 1
        try {
            $health = Invoke-RestMethod -Uri "http://127.0.0.1:$Port/health" -TimeoutSec 2
            break
        }
        catch {
        }
    }
    if (-not $health) {
        throw "健康检查失败。查看日志: $($paths.Logs)"
    }

    Write-Host ("独立包启动通过: " + ($health | ConvertTo-Json -Compress))
}
finally {
    Stop-DocPreviewGateway -InstallDir $root -TaskName "__docpreview_test_never_exists__"
    if ($runner) {
        Stop-Process -Id $runner.Id -Force -ErrorAction SilentlyContinue
    }

    if (-not $KeepArtifacts) {
        foreach ($directory in @($paths.Config, $paths.Secrets, $paths.Data, $paths.Logs)) {
            if (-not (Test-Path -LiteralPath $directory)) {
                continue
            }
            $resolved = (Resolve-Path -LiteralPath $directory).Path
            if ($resolved.StartsWith($root + "\", [System.StringComparison]::OrdinalIgnoreCase)) {
                Remove-Item -LiteralPath $resolved -Recurse -Force
            }
        }
    }
}
