<# 查/起归档中心 Worker（扫描与归档任务由它执行）。 #>
[CmdletBinding()]
param(
    [string[]]$Services = @('SharePointMonitoring.Api', 'SharePointMonitoring.Worker'),
    [string]$LogFile = 'C:\SharePointMonitoring\tools\worker-status.log'
)
$lines = New-Object System.Collections.Generic.List[string]
function Say([string]$t) { $lines.Add($t) | Out-Null; Write-Host $t }
foreach ($name in $Services) {
    $svc = Get-Service -Name $name -ErrorAction SilentlyContinue
    if (-not $svc) { Say ("$name ：服务不存在"); continue }
    Say ("$name ：" + $svc.Status + " / " + $svc.StartType)
    if ($svc.Status -ne 'Running') {
        Say ("  尝试启动…")
        try { Start-Service -Name $name -ErrorAction Stop; Start-Sleep -Seconds 3; Say ("  现在：" + (Get-Service -Name $name).Status) }
        catch { Say ("  启动失败：" + $_.Exception.Message) }
    }
}
Say '-- 相关进程 --'
Get-Process -Name 'Monitoring.Worker','Monitoring.Api','dotnet','w3wp' -ErrorAction SilentlyContinue |
    Select-Object Name, Id, @{n='MB';e={[math]::Round($_.WorkingSet64/1MB)}} |
    ForEach-Object { Say ('  ' + $_.Name + ' PID=' + $_.Id + ' ' + $_.MB + 'MB') }
Say 'done'
$lines | Set-Content -LiteralPath $LogFile -Encoding UTF8
