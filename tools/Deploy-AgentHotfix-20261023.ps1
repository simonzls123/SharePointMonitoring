[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$StageDll,
    [string]$AgentDir = 'C:\Users\User\Documents\WfeAgent',
    [string]$ServiceName = 'SharePointMonitoring.Agent1',
    [string]$BackupRoot = 'C:\ProgramData\SharePointMonitoring\backups'
)

$ErrorActionPreference = 'Stop'
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$source = [IO.Path]::GetFullPath($StageDll)
$target = Join-Path $AgentDir 'Monitoring.Agent.dll'
if (-not (Test-Path -LiteralPath $source)) { throw "暂存 DLL 不存在：$source" }
if (-not (Test-Path -LiteralPath $target)) { throw "现场 DLL 不存在：$target" }

$backupDir = Join-Path $BackupRoot "WfeAgent-hotfix-$stamp"
New-Item -ItemType Directory -Force -Path $backupDir | Out-Null
Copy-Item -LiteralPath $target -Destination (Join-Path $backupDir 'Monitoring.Agent.dll') -Force

$service = Get-Service -Name $ServiceName -ErrorAction Stop
if ($service.Status -ne 'Stopped') {
    Stop-Service -Name $ServiceName -Force
    $service.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(60))
}

try {
    Copy-Item -LiteralPath $source -Destination $target -Force
    Start-Service -Name $ServiceName
    $service.WaitForStatus('Running', [TimeSpan]::FromSeconds(60))
    Start-Sleep -Seconds 15
    $service.Refresh()
    if ($service.Status -ne 'Running') { throw "Agent 服务未保持运行：$($service.Status)" }

    $result = [ordered]@{
        stamp = $stamp
        status = 'PASS'
        service = $service.Status.ToString()
        dllHash = (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash
        backup = $backupDir
    }
    $resultPath = Join-Path $BackupRoot "agent-hotfix-$stamp-result.json"
    $result | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $resultPath -Encoding UTF8
    Write-Output "RESULT=$resultPath"
} catch {
    Stop-Service -Name $ServiceName -Force -ErrorAction SilentlyContinue
    Copy-Item -LiteralPath (Join-Path $backupDir 'Monitoring.Agent.dll') -Destination $target -Force
    Start-Service -Name $ServiceName
    throw
}
