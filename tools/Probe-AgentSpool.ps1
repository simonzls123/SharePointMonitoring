<#
.SYNOPSIS
Read-only Agent queue/spool and recent error diagnosis without printing configuration secrets.
#>
[CmdletBinding()]
param(
    [string]$LogPath = 'C:\SharePointMonitoring\tools\probe-agent-spool.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# probe agent spool " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8
$svc = Get-Service -Name 'SharePointMonitoring.Agent' -ErrorAction SilentlyContinue
W ("service=" + $(if ($svc) { $svc.Status } else { 'NotFound' }))
$root = 'C:\ProgramData\SharePointMonitoring\Agent'
foreach ($sub in @('queue', 'quarantine')) {
    $dir = Join-Path $root $sub
    $files = @(Get-ChildItem -LiteralPath $dir -File -ErrorAction SilentlyContinue | Sort-Object LastWriteTime)
    W ("$sub files=" + $files.Count + " bytes=" + (($files | Measure-Object Length -Sum).Sum))
    $files | Select-Object -First 10 | ForEach-Object {
        W ("  " + $_.LastWriteTime.ToString('yyyy-MM-dd HH:mm:ss') + " " + $_.Length + " " + $_.Name)
    }
    if ($sub -eq 'queue' -and $files.Count -gt 0) {
        W "--- oldest queue JSON head ---"
        $head = Get-Content -LiteralPath $files[0].FullName -Raw -Encoding UTF8 -ErrorAction SilentlyContinue
        if ($head) { W ($head.Substring(0, [Math]::Min(2000, $head.Length))) }
    }
}
W "--- recent Monitoring.Agent warnings/errors ---"
Get-WinEvent -FilterHashtable @{ LogName='Application'; StartTime=(Get-Date).AddHours(-2); Level=1,2,3 } -MaxEvents 300 -ErrorAction SilentlyContinue |
    Where-Object { $_.ProviderName -eq 'SharePointMonitoring.Agent' } | Select-Object -First 12 | ForEach-Object {
        W ("[" + $_.TimeCreated.ToString('HH:mm:ss') + "] id=" + $_.Id + " " + $_.LevelDisplayName)
        W $_.Message
    }
W 'probe-agent-spool-done'
