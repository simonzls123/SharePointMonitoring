<# 重启目标机上的 DocPreview 服务（走计划任务，避免 WMI 无权限）。 #>
[CmdletBinding()]
param([string]$TargetHost = '192.0.2.3', [string]$ServiceName = 'DocPreview')

$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..\..')).Path
$remoteLog = 'C:\SharePointMonitoring\tools\docpreview-restart.log'
& (Join-Path $repo 'tools\Run-OnSharePoint.ps1') `
    -ScriptPath (Join-Path $PSScriptRoot 'remote\DocPreview-RestartService.ps1') `
    -ScriptArguments "-ServiceName $ServiceName -LogFile `"$remoteLog`"" `
    -LogFile $remoteLog -TimeoutSeconds 300 -RemoteHost $TargetHost | Out-Host
