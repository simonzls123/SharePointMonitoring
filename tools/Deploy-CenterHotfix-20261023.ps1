[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$StageRoot,
    [string]$CenterDir = 'C:\WebApps\Center',
    [string]$PoolName = 'spm',
    [string]$BackupRoot = 'C:\ProgramData\SharePointMonitoring\backups',
    [string]$HealthUrl = 'http://127.0.0.1:5000/health'
)

$ErrorActionPreference = 'Stop'
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$script:logLines = [System.Collections.Generic.List[string]]::new()

function Log([string]$message) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $message
    $script:logLines.Add($line)
    Write-Host $line
}

function Assert-Administrator {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = [Security.Principal.WindowsPrincipal]::new($identity)
    if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw '部署需要管理员权限'
    }
}

function Invoke-Robocopy([string]$source, [string]$destination) {
    New-Item -ItemType Directory -Force -Path $destination | Out-Null
    $copyArgs = @($source, $destination, '/E', '/R:2', '/W:2', '/NFL', '/NDL', '/NJH', '/NJS')
    & robocopy @copyArgs | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "robocopy 失败：$source -> $destination，退出码 $LASTEXITCODE" }
}

function Backup-StageOverlay([string]$sourceRoot, [string]$liveRoot, [string]$destinationRoot) {
    $sourceFull = [IO.Path]::GetFullPath($sourceRoot).TrimEnd('\')
    foreach ($sourceFile in (Get-ChildItem -LiteralPath $sourceFull -File -Recurse)) {
        $relative = $sourceFile.FullName.Substring($sourceFull.Length).TrimStart('\')
        $liveFile = Join-Path $liveRoot $relative
        if (Test-Path -LiteralPath $liveFile) {
            $backupFile = Join-Path $destinationRoot $relative
            New-Item -ItemType Directory -Force -Path (Split-Path $backupFile) | Out-Null
            Copy-Item -LiteralPath $liveFile -Destination $backupFile -Force
        }
    }
}

Assert-Administrator
$stage = [IO.Path]::GetFullPath($StageRoot).TrimEnd('\')
$center = [IO.Path]::GetFullPath($CenterDir).TrimEnd('\')
$wwwroot = Join-Path $center 'wwwroot'
$stageCenter = Join-Path $stage 'Center'
$stageWeb = Join-Path $stage 'Web'
if (-not (Test-Path -LiteralPath (Join-Path $stageCenter 'Monitoring.Api.dll'))) {
    throw "暂存目录缺少 Center\Monitoring.Api.dll：$stage"
}
if (-not (Test-Path -LiteralPath (Join-Path $stageWeb 'index.html'))) {
    throw "暂存目录缺少 Web\index.html：$stage"
}

$backup = Join-Path $BackupRoot "CenterHotfix-$stamp"
New-Item -ItemType Directory -Force -Path $backup | Out-Null
Backup-StageOverlay $stageCenter $center (Join-Path $backup 'Center')
Backup-StageOverlay $stageWeb $wwwroot (Join-Path $backup 'Web')
Log "已备份将被覆盖的 API 与前端文件：$backup"

Import-Module WebAdministration
Log "停止应用池 $PoolName"
Stop-WebAppPool -Name $PoolName
$deadline = (Get-Date).AddSeconds(45)
do {
    Start-Sleep -Seconds 2
    $state = (Get-WebAppPoolState -Name $PoolName).Value
} while ($state -ne 'Stopped' -and (Get-Date) -lt $deadline)
if ($state -ne 'Stopped') { throw "应用池 $PoolName 未停止，当前状态：$state" }

try {
    Invoke-Robocopy $stageCenter $center
    Invoke-Robocopy $stageWeb $wwwroot
    Log "API 与前端增量文件已更新"

    Start-WebAppPool -Name $PoolName
    Log "应用池 $PoolName 已启动，等待健康检查"
    $deadline = (Get-Date).AddSeconds(120)
    $healthy = $false
    do {
        Start-Sleep -Seconds 3
        try {
            $response = Invoke-WebRequest $HealthUrl -UseBasicParsing -TimeoutSec 10
            if ([int]$response.StatusCode -eq 200) { $healthy = $true; break }
        } catch { }
    } while ((Get-Date) -lt $deadline)
    if (-not $healthy) { throw "/health 在 120 秒内未恢复" }

    $headers = @{ 'X-User' = 'deployment-check'; 'X-Role' = 'SystemAdmin' }
    $full = Invoke-RestMethod 'http://127.0.0.1:5000/api/health/full' -Headers $headers -TimeoutSec 20
    $result = [ordered]@{
        stamp = $stamp
        status = 'PASS'
        backup = $backup
        health = $full
        log = $script:logLines
    }
    $resultPath = Join-Path $BackupRoot "center-hotfix-$stamp-result.json"
    $result | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath $resultPath -Encoding UTF8
    Log "增量发布完成：$resultPath"
} catch {
    Log ("增量发布失败，开始回滚：" + $_.Exception.Message)
    Stop-WebAppPool -Name $PoolName -ErrorAction SilentlyContinue
    Start-Sleep -Seconds 3
    if (Test-Path (Join-Path $backup 'Center')) {
        Invoke-Robocopy (Join-Path $backup 'Center') $center
    }
    if (Test-Path (Join-Path $backup 'Web')) {
        Invoke-Robocopy (Join-Path $backup 'Web') $wwwroot
    }
    Start-WebAppPool -Name $PoolName
    throw
}
