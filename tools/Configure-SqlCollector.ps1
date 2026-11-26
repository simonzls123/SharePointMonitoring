<#
.SYNOPSIS
配置 SqlCollector：显式开启采集模块（Fail-Closed 默认全关）+ 明确中心地址 + 重启服务。

.DESCRIPTION
现场问题：appsettings.json 里 "Modules": {}，而 SqlCollectorOptions.IsModuleEnabled 对未列出的模块返回 false
（设计上的 Fail-Closed），于是**一条 SQL 数据都不采集**，SQL 压力页只能看到很久以前的历史数据。
本脚本把 12 个 SQL 模块显式置为 Enabled，并保留人工已设的 AllowRemoteOverride。

.EXAMPLE
.\Configure-SqlCollector.ps1
#>
[CmdletBinding()]
param(
    [string]$ConfigPath = 'C:\SharePointMonitoring\SqlCollector\appsettings.json',
    [string]$ServiceName = 'SharePointMonitoring.SqlCollector',
    [string]$CenterBaseUrl = 'http://127.0.0.1:5000',
    [string[]]$Modules = @('Connections', 'ActiveRequests', 'WaitStats', 'FileIo', 'TempDb', 'Deadlocks',
        'DatabaseCapacity', 'BackupHistory', 'TopSql', 'QueryPlan', 'IndexHealth', 'AvailabilityGroup'),
    [string]$LogPath = 'C:\SharePointMonitoring\tools\configure-sqlcollector.log'
)
$ErrorActionPreference = 'Stop'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}
trap {
    W ("!!! 异常终止: " + $_.Exception.Message)
    W ("   at " + $_.InvocationInfo.PositionMessage)
    exit 1
}
Set-Content -LiteralPath $LogPath -Value ("# 配置 SqlCollector " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8

if (-not (Test-Path -LiteralPath $ConfigPath)) { throw "配置文件不存在: $ConfigPath" }
$ts = Get-Date -Format 'yyyyMMdd-HHmmss'
Copy-Item -LiteralPath $ConfigPath -Destination "$ConfigPath.bak-$ts" -Force
W "已备份 $ConfigPath -> $ConfigPath.bak-$ts"

$json = Get-Content -LiteralPath $ConfigPath -Raw -Encoding UTF8 | ConvertFrom-Json
if (-not $json.SqlCollector) { throw "配置缺少 SqlCollector 节" }

function Set-Prop($obj, [string]$name, $value) {
    if ($obj.PSObject.Properties.Name -contains $name) { $obj.$name = $value }
    else { $obj | Add-Member -NotePropertyName $name -NotePropertyValue $value }
}

$before = @($json.SqlCollector.Modules.PSObject.Properties.Name)
W ("修改前已配置模块: {0}" -f ($(if ($before.Count) { $before -join ',' } else { '（空 = 全部按关闭处理）' })))

Set-Prop $json.SqlCollector 'CenterBaseUrl' $CenterBaseUrl
if (-not ($json.SqlCollector.PSObject.Properties.Name -contains 'HeartbeatIntervalSeconds')) {
    Set-Prop $json.SqlCollector 'HeartbeatIntervalSeconds' 60
}

$map = @{}
foreach ($p in $json.SqlCollector.Modules.PSObject.Properties) { $map[$p.Name] = $p.Value }
foreach ($m in $Modules) {
    if ($map.ContainsKey($m) -and $map[$m].PSObject.Properties.Name -contains 'Enabled') {
        $map[$m].Enabled = $true
        if (-not ($map[$m].PSObject.Properties.Name -contains 'AllowRemoteOverride')) { $map[$m] | Add-Member -NotePropertyName AllowRemoteOverride -NotePropertyValue $true }
    } else {
        $map[$m] = [pscustomobject]@{ Enabled = $true; AllowRemoteOverride = $true }
    }
}
Set-Prop $json.SqlCollector 'Modules' ([pscustomobject]$map)

$json | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $ConfigPath -Encoding UTF8
W ("已写入配置：CenterBaseUrl=$CenterBaseUrl，启用模块 {0} 个：{1}" -f $Modules.Count, ($Modules -join ','))

W "重启服务 $ServiceName"
Restart-Service -Name $ServiceName -Force -ErrorAction Stop
Start-Sleep -Seconds 8
$svc = Get-Service -Name $ServiceName
W ("服务状态：{0}" -f $svc.Status)

# 观察一次心跳是否被中心接受
Start-Sleep -Seconds 20
try {
    $hdr = @{ 'X-User' = 'config-check'; 'X-Role' = 'SystemAdmin' }
    $agents = Invoke-RestMethod -Uri ($CenterBaseUrl + '/api/agents') -Headers $hdr -TimeoutSec 20
    $row = $agents.items | Where-Object { $_.agentId -eq 'SQLCOLLECTOR-14' }
    if ($row) { W ("中心记录：状态={0} 心跳={1} 版本={2}" -f $row.status, $row.lastHeartbeat, $row.agentVersion) }
} catch { W ("查询中心失败: " + $_.Exception.Message) }
W "configure-sqlcollector-done"
