<#
.SYNOPSIS
Point Monitoring.Agent at a (new) SQL ingest login, then start the service and report health (ASCII only).

.DESCRIPTION
Used after tools\Provision-AgentSqlLogin.ps1 created a per-server login:
  1) rewrite Agent.SqlConnectionString in appsettings.json (backup kept)
  2) set the service to auto-start and start it
  3) wait, then print recent Agent event-log entries + state-file timestamps so we can tell whether
     direct-SQL ingest really works (no more BlockedConfiguration 51061).

.EXAMPLE
.\Set-AgentSqlConnection.ps1 -LoginName spm_agent_16 -Password 'xxx' -ServiceName SharePointMonitoring.Agent
#>
[CmdletBinding()]
param(
    [string]$InstallDir = 'C:\SharePointMonitoring\Agent',
    [string]$ServiceName = 'SharePointMonitoring.Agent',
    [string]$SqlServer = '192.0.2.6',
    [string]$Database = 'SharePointMonitoring',
    [Parameter(Mandatory = $true)][string]$LoginName,
    [Parameter(Mandatory = $true)][string]$Password,
    [int]$WaitSeconds = 90,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\set-agent-sql.log'
)
$ErrorActionPreference = 'Stop'
function W([string]$m) {
    Write-Host $m
    try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { }
}
trap { W ("!!! ERROR: " + $_.Exception.Message); exit 1 }
Set-Content -LiteralPath $LogPath -Value ("# set agent sql " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8

$cfgPath = Join-Path $InstallDir 'appsettings.json'
if (-not (Test-Path -LiteralPath $cfgPath)) { throw "appsettings.json not found: $cfgPath" }
$ts = Get-Date -Format 'yyyyMMdd-HHmmss'
Copy-Item -LiteralPath $cfgPath -Destination "$cfgPath.bak-$ts" -Force
W "backup -> $cfgPath.bak-$ts"

$json = Get-Content -LiteralPath $cfgPath -Raw -Encoding UTF8 | ConvertFrom-Json
$cs = "Server=$SqlServer;Database=$Database;User Id=$LoginName;Password=$Password;TrustServerCertificate=True;Encrypt=True"
if ($json.Agent.PSObject.Properties.Name -contains 'SqlConnectionString') { $json.Agent.SqlConnectionString = $cs }
else { $json.Agent | Add-Member -NotePropertyName SqlConnectionString -NotePropertyValue $cs }
if ($json.Agent.PSObject.Properties.Name -contains 'IngestTransport') { $json.Agent.IngestTransport = 'SqlStoredProcedure' }
else { $json.Agent | Add-Member -NotePropertyName IngestTransport -NotePropertyValue 'SqlStoredProcedure' }
$json | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $cfgPath -Encoding UTF8
W ("SqlConnectionString -> User Id=$LoginName（密码已写入，日志里不回显）")

W ("starting service $ServiceName (auto)")
Set-Service -Name $ServiceName -StartupType Automatic -ErrorAction SilentlyContinue
Restart-Service -Name $ServiceName -Force
Start-Sleep -Seconds 15
W ("service state: " + (Get-Service -Name $ServiceName).Status)

W ("waiting $WaitSeconds s for first ingest cycle ...")
Start-Sleep -Seconds $WaitSeconds

$evts = Get-WinEvent -FilterHashtable @{ LogName = 'Application'; ProviderName = 'SharePointMonitoring.Agent'; StartTime = (Get-Date).AddMinutes(-5) } -MaxEvents 12 -ErrorAction SilentlyContinue
if ($evts) {
    W "== recent agent events =="
    foreach ($e in $evts) { W ("  [{0:HH:mm:ss}] {1}: {2}" -f $e.TimeCreated, $e.LevelDisplayName, (($e.Message -split "`r?`n")[0])) }
} else { W "no recent agent events (good: no warnings)" }

$stateDir = 'C:\ProgramData\SharePointMonitoring\Agent\state'
foreach ($f in @('identity.json', 'cursors.json', 'ulscursors.json')) {
    $fp = Join-Path $stateDir $f
    if (Test-Path -LiteralPath $fp) { W ("{0} last write {1:HH:mm:ss}" -f $f, (Get-Item -LiteralPath $fp).LastWriteTime) }
}
$spool = 'C:\ProgramData\SharePointMonitoring\Agent\spool'
if (Test-Path -LiteralPath $spool) {
    $files = Get-ChildItem -LiteralPath $spool -File -Recurse -ErrorAction SilentlyContinue
    W ("spool files: {0}" -f $files.Count)
}
W "set-agent-sql-done"
