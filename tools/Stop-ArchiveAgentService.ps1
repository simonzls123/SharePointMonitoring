<#
.SYNOPSIS
停/起归档 Agent 服务（演练准备用：先停下，避免"要演练的文件被正常速度秒归档完"）。

.EXAMPLE
.\tools\Run-OnSharePoint.ps1 -ScriptPath tools\Stop-ArchiveAgentService.ps1 -ScriptArguments '-Action stop' -RemoteHost WIN-BTK47LMFDFJ
#>
[CmdletBinding()]
param(
    [ValidateSet('stop', 'start', 'status')][string]$Action = 'status',
    [string]$ServiceName = 'SharePointArchiveAgent',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\agent-service.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# agent 服务 " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8
switch ($Action) {
    'stop' {
        Stop-Service -Name $ServiceName -Force -ErrorAction SilentlyContinue
        for ($i = 0; $i -lt 30; $i++) { $s = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue; if (-not $s -or $s.Status -eq 'Stopped') { break }; Start-Sleep -Seconds 1 }
    }
    'start' { Start-Service -Name $ServiceName -ErrorAction SilentlyContinue; Start-Sleep -Seconds 10 }
}
$svc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
W ("服务 {0} 状态 = {1}" -f $ServiceName, $(if ($svc) { $svc.Status } else { '不存在' }))
$procs = @(Get-Process -Name 'Archive.Agent' -ErrorAction SilentlyContinue)
W ("Archive.Agent 进程数 = {0}" -f $procs.Count)
W 'agent-service-done'
