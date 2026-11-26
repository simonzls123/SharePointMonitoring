[CmdletBinding()]
param(
    [string]$LogRoot = 'C:\inetpub\logs\LogFiles',
    [string]$HealthUrl = 'http://127.0.0.1:5000/health'
)

$ErrorActionPreference = 'Stop'
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$rotated = [System.Collections.Generic.List[object]]::new()
$todayUtc = [DateTime]::UtcNow.ToString('yyMMdd')
Stop-Service W3SVC -Force
(Get-Service W3SVC).WaitForStatus('Stopped', [TimeSpan]::FromSeconds(60))
try {
    $currentLogs = Get-ChildItem -LiteralPath $LogRoot -Recurse -Filter "u_ex$todayUtc.log" -File
    foreach ($log in $currentLogs) {
        $header = Get-Content -LiteralPath $log.FullName -TotalCount 10 |
            Where-Object { $_ -like '#Fields:*' } |
            Select-Object -First 1
        if ($header -like '*cs-host*' -and $header -like '*cs-bytes*' -and $header -like '*sc-bytes*') {
            continue
        }

        $target = Join-Path $log.DirectoryName ("u_ex$todayUtc.before-host-fields-$stamp.log")
        if (Test-Path -LiteralPath $target) { throw "归档日志目标已存在：$target" }
        Rename-Item -LiteralPath $log.FullName -NewName (Split-Path $target -Leaf)
        $rotated.Add([pscustomobject]@{ Source = $log.FullName; Archive = $target })
    }
} catch {
    Start-Service W3SVC
    throw
}

Start-Service W3SVC
(Get-Service W3SVC).WaitForStatus('Running', [TimeSpan]::FromSeconds(60))
$deadline = (Get-Date).AddSeconds(90)
do {
    Start-Sleep -Seconds 2
    $service = Get-Service W3SVC
    try {
        $health = Invoke-WebRequest $HealthUrl -UseBasicParsing -TimeoutSec 10
        $healthy = $service.Status -eq 'Running' -and [int]$health.StatusCode -eq 200
    } catch {
        $healthy = $false
    }
} while (-not $healthy -and (Get-Date) -lt $deadline)
if (-not $healthy) { throw 'W3SVC 或中心健康检查在 90 秒内未恢复' }

$result = [ordered]@{
    stamp = $stamp
    status = 'PASS'
    rotated = $rotated
    service = (Get-Service W3SVC).Status.ToString()
    health = $health.StatusCode
}
$resultPath = "C:\ProgramData\SharePointMonitoring\backups\iis-log-rotation-$stamp.json"
$result | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $resultPath -Encoding UTF8
Write-Output "RESULT=$resultPath"
