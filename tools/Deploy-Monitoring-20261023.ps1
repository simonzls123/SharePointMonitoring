[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$StageRoot,
    [string]$CenterDir = 'C:\WebApps\Center',
    [string]$AgentRoot = 'C:\Users\User\Documents',
    [string]$PoolName = 'spm',
    [string]$BackupRoot = 'C:\ProgramData\SharePointMonitoring\backups'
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

function Invoke-Robocopy([string]$source, [string]$destination, [string[]]$extra = @()) {
    New-Item -ItemType Directory -Force -Path $destination | Out-Null
    $copyArgs = @($source, $destination, '/E', '/R:2', '/W:2', '/NFL', '/NDL', '/NJH', '/NJS') + $extra
    & robocopy @copyArgs | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "robocopy 失败：$source -> $destination，退出码 $LASTEXITCODE" }
}

function Stop-ServiceIfPresent([string]$name) {
    $service = Get-Service -Name $name -ErrorAction SilentlyContinue
    if ($service -and $service.Status -ne 'Stopped') {
        Log "停止服务 $name"
        Stop-Service -Name $name -Force
        $service.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(45))
    }
}

function Start-ServiceIfPresent([string]$name) {
    $service = Get-Service -Name $name -ErrorAction SilentlyContinue
    if ($service) {
        Log "启动服务 $name"
        Start-Service -Name $name
        $service.WaitForStatus('Running', [TimeSpan]::FromSeconds(45))
    }
}

function Backup-Directory([string]$source, [string]$label) {
    $destination = Join-Path $BackupRoot "$label-$stamp"
    Log "备份 $source -> $destination"
    Invoke-Robocopy $source $destination
    return $destination
}

Assert-Administrator
$stage = [IO.Path]::GetFullPath($StageRoot).TrimEnd('\')
if (-not (Test-Path -LiteralPath (Join-Path $stage 'Center\Monitoring.Api.dll'))) {
    throw "暂存目录缺少 Center\Monitoring.Api.dll：$stage"
}
if (-not (Test-Path -LiteralPath (Join-Path $stage 'Web\index.html'))) {
    throw "暂存目录缺少 Web\index.html：$stage"
}
New-Item -ItemType Directory -Force -Path $BackupRoot | Out-Null
Log "部署开始 stage=$stage"

$services = @(
    'SharePointMonitoring.Agent1',
    'SharePointMonitoring.SqlCollector1',
    'SharePointMonitoring.Worker1',
    'SharePoint Monitoring FarmInventory111'
)
foreach ($name in $services) { Stop-ServiceIfPresent $name }

Import-Module WebAdministration
Log "停止应用池 $PoolName"
Stop-WebAppPool -Name $PoolName
Start-Sleep -Seconds 3

$centerBackup = Backup-Directory $CenterDir 'Center'
$wfeBackup = Backup-Directory (Join-Path $AgentRoot 'WfeAgent') 'WfeAgent'
$sqlBackup = Backup-Directory (Join-Path $AgentRoot 'SqlCollector') 'SqlCollector'
$workerBackup = Backup-Directory (Join-Path $AgentRoot 'Worker') 'Worker'
$farmBackup = Backup-Directory (Join-Path $AgentRoot 'FarmInventory') 'FarmInventory'

Invoke-Robocopy (Join-Path $stage 'Center') $CenterDir
Copy-Item -LiteralPath (Join-Path $centerBackup 'appsettings.json') -Destination (Join-Path $CenterDir 'appsettings.json') -Force
if (Test-Path (Join-Path $centerBackup 'appsettings.Development.json')) {
    Copy-Item -LiteralPath (Join-Path $centerBackup 'appsettings.Development.json') -Destination (Join-Path $CenterDir 'appsettings.Development.json') -Force
}
Copy-Item -LiteralPath (Join-Path $stage 'Center\web.config') -Destination (Join-Path $CenterDir 'web.config') -Force

$archiveRoot = 'C:\SharePointMonitoring\Archive'
$storageRoot = Join-Path $archiveRoot 'Storage'
$sharePointRoot = Join-Path $archiveRoot 'SharePoint'
New-Item -ItemType Directory -Force -Path $storageRoot, $sharePointRoot | Out-Null
& icacls.exe $archiveRoot /grant 'IIS AppPool\spm:(OI)(CI)M' /T /C | Out-Null

$centerConfigPath = Join-Path $CenterDir 'appsettings.json'
$centerConfig = Get-Content -Raw -LiteralPath $centerConfigPath | ConvertFrom-Json
$centerConfig.Archive.StorageRoot = $storageRoot
$centerConfig.Archive.SharePointRoot = $sharePointRoot
$centerConfig.Archive.OpenUrlBase = 'http://192.0.2.3:5000/api/archive/open'
$centerConfig | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath $centerConfigPath -Encoding UTF8

$wwwroot = Join-Path $CenterDir 'wwwroot'
New-Item -ItemType Directory -Force -Path $wwwroot | Out-Null
Invoke-Robocopy (Join-Path $stage 'Web') $wwwroot

Invoke-Robocopy (Join-Path $stage 'WfeAgent') (Join-Path $AgentRoot 'WfeAgent') @(
    '/XF', 'appsettings.json', 'appsettings.Development.json'
)
Invoke-Robocopy (Join-Path $stage 'SqlCollector') (Join-Path $AgentRoot 'SqlCollector') @(
    '/XF', 'appsettings.json', 'appsettings.Development.json'
)
Invoke-Robocopy (Join-Path $stage 'Worker') (Join-Path $AgentRoot 'Worker') @(
    '/XF', 'appsettings.json', 'appsettings.Development.json'
)
Invoke-Robocopy (Join-Path $stage 'FarmInventory') (Join-Path $AgentRoot 'FarmInventory') @(
    '/XF', 'accesscollector.config.json'
)

$accessConfigPath = Join-Path $AgentRoot 'FarmInventory\accesscollector.config.json'
$accessConfig = Get-Content -Raw -LiteralPath $accessConfigPath | ConvertFrom-Json
$accessConfig | Add-Member -NotePropertyName HeartbeatIntervalSeconds -NotePropertyValue 60 -Force
$accessConfig | Add-Member -NotePropertyName InventoryIntervalSeconds -NotePropertyValue 900 -Force
$accessConfig | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $accessConfigPath -Encoding UTF8

Log "重新启动 $PoolName"
Start-WebAppPool -Name $PoolName
foreach ($name in $services) { Start-ServiceIfPresent $name }

Log '重启 W3SVC 以使新增 W3C 日志字段生效'
Restart-Service W3SVC -Force
Start-Sleep -Seconds 8

$deadline = (Get-Date).AddSeconds(120)
$healthy = $false
do {
    try {
        $response = Invoke-WebRequest 'http://127.0.0.1:5000/health' -UseBasicParsing -TimeoutSec 10
        if ([int]$response.StatusCode -eq 200) { $healthy = $true; break }
    } catch { }
    Start-Sleep -Seconds 3
} while ((Get-Date) -lt $deadline)
if (-not $healthy) { throw '/health 在 120 秒内未恢复' }

$full = Invoke-RestMethod 'http://127.0.0.1:5000/api/health/full' -Headers @{
    'X-User' = 'deployment-check'
    'X-Role' = 'SystemAdmin'
} -TimeoutSec 20
Log ("health/full={0}; schema={1}" -f $full.status, $full.schema)

$result = [ordered]@{
    stamp = $stamp
    status = 'PASS'
    centerBackup = $centerBackup
    wfeBackup = $wfeBackup
    sqlBackup = $sqlBackup
    workerBackup = $workerBackup
    farmBackup = $farmBackup
    health = $full
    log = $script:logLines
}
$resultPath = Join-Path $BackupRoot "deploy-$stamp-result.json"
$result | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath $resultPath -Encoding UTF8
Log "部署完成，结果：$resultPath"
