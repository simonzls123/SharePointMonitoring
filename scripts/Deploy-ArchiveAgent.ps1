<#
.Deploy-ArchiveAgent.ps1 - one-command deployment for an Archive Agent instance (PRD V1.1 R1).
Each site collection gets its own Archive.Agent Windows Service instance (same package, per-site install dir + config).
Usage examples:
  .\Deploy-ArchiveAgent.ps1 -SiteUrl https://sp2019.contoso.local/sites/siteA `
      -AgentId ARCHIVE-AGENT-SITE-A -Token <token> -CenterBaseUrl http://192.0.2.6:5000 `
      -WorkerSlots 4 -SharePointRoot D:\SharePointData
  Multiple site collections = run once per site; service name ArchiveAgent-<siteKey> derived from SiteUrl.
  -SkipServiceRegistration: prepare install dir + config only (no service registration).
  -VerifyOnly: check files/service state of an existing instance (no overwrite, no registration).
NOTE: keep this file ASCII-only (PowerShell 5.1 reads non-BOM UTF-8 as ANSI and fails to parse CJK).
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$SiteUrl,          # site collection this instance is bound to (claim routing)
    [string]$AgentId,                                        # default ArchiveAgent-<siteKey>
    [string]$InstallDir,                                     # default C:\Program Files\ArchiveAgent\<siteKey>
    [string]$PackageDir,                                     # default ..\publish\archive-agent
    [string]$CenterBaseUrl = "http://192.0.2.6:5000",
    [string]$Token,                                          # center agent token
    [int]$WorkerSlots = 2,                                   # in-process concurrent archive slots (2~4 for big libraries)
    [int]$HeartbeatIntervalSeconds = 5,
    [int]$WorkerLeaseSeconds = 60,
    [int]$PollIntervalSeconds = 15,
    [int]$LeaseSeconds = 300,
    [string]$SharePointRoot = "",                            # local SharePoint content root (LocalFile gateway; ignored by SOM build)
    [string]$FarmId = "SP2019-FARM-01",
    [long]$MaxBytesPerSecond = 0,
    [int]$BufferSize = 1048576,
    [string]$ServiceAccount = "LocalSystem",
    [string]$ServicePassword,                                # required when -ServiceAccount is a domain account
    [string]$ServiceName,                                    # default ArchiveAgent-<siteKey>
    [switch]$SkipServiceRegistration,
    [switch]$VerifyOnly
)

$ErrorActionPreference = "Stop"
$script:Stage = "init"

function Write-Step([string]$message) { Write-Host "[$script:Stage] $message" }

function Test-Administrator {
    $id = [System.Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object System.Security.Principal.WindowsPrincipal($id)
    return $principal.IsInRole([System.Security.Principal.WindowsBuiltInRole]::Administrator)
}

# ---- derive siteKey (last URL path segment; fallback: MD5 short code) ----
$siteKey = ""
if ($SiteUrl -match "://([^/]+)(/.*)?$") {
    $path = $Matches[2]
    if ($path) {
        $last = ($path.TrimEnd('/') -split '/')[-1]
        if ($last -and $last -notmatch '[\W]') { $siteKey = $last }
    }
}
if (-not $siteKey) {
    $h = [BitConverter]::ToString([System.Security.Cryptography.MD5]::Create().ComputeHash([Text.Encoding]::UTF8.GetBytes($SiteUrl)))
    $siteKey = "site-" + $h.Substring(0, 6).ToLowerInvariant()
}
if (-not $AgentId) { $AgentId = "ArchiveAgent-$siteKey" }
if (-not $ServiceName) { $ServiceName = "ArchiveAgent-$siteKey" }
if (-not $InstallDir) { $InstallDir = "C:\Program Files\ArchiveAgent\$siteKey" }

# ---- preflight ----
$script:Stage = "runtime"
$dotnet = (Get-Command dotnet.exe -ErrorAction SilentlyContinue).Source
if (-not $dotnet -and (Test-Path "C:\Program Files\dotnet\dotnet.exe")) { $dotnet = "C:\Program Files\dotnet\dotnet.exe" }
if (-not $dotnet) { Write-Step "warning: dotnet.exe not found (only needed for SOM rebuild; net472 runtime is in-box on Windows)" }

if (-not $VerifyOnly) {
    if (-not $SkipServiceRegistration -and -not (Test-Administrator)) {
        throw "Service registration requires elevation; run as Administrator or use -SkipServiceRegistration to only prepare files"
    }
    if ($AgentId -notmatch '^[A-Za-z0-9_.-]{1,100}$') { throw "AgentId contains invalid characters: $AgentId" }

    # ---- package copy ----
    $script:Stage = "package"
    if (-not $PackageDir) { $PackageDir = Join-Path $PSScriptRoot "..\publish\archive-agent" }
    if (-not (Test-Path $PackageDir)) { throw "Package dir not found: $PackageDir (publish first: dotnet publish src/Archive.Agent -o publish/archive-agent)" }
    New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null
    Copy-Item -Path (Join-Path $PackageDir "*") -Destination $InstallDir -Recurse -Force
    Write-Step "copied package -> $InstallDir"

    # ---- per-instance config generation ----
    $script:Stage = "config"
    if (-not $Token) { throw "Archive Agent requires -Token (must match the center-registered token; see scripts/New-AgentToken.ps1)" }
    $cfg = [ordered]@{
        AgentId = $AgentId
        SiteUrl = $SiteUrl
        CenterBaseUrl = $CenterBaseUrl
        Token = $Token
        Version = "1.1.0"
        FarmId = $FarmId
        PollIntervalSeconds = $PollIntervalSeconds
        LeaseSeconds = $LeaseSeconds
        HeartbeatIntervalSeconds = $HeartbeatIntervalSeconds
        WorkerLeaseSeconds = $WorkerLeaseSeconds
        WorkerSlots = $WorkerSlots
        SharePointRoot = $SharePointRoot
        MaxBytesPerSecond = $MaxBytesPerSecond
        BufferSize = $BufferSize
        VerifyAfterCommit = $true
        ProgressIntervalBytes = 33554432
        MaxRetries = 3
    }
    $cfg | ConvertTo-Json | Set-Content -Path (Join-Path $InstallDir "archiveagent.config.json") -Encoding UTF8
    Write-Step "wrote archiveagent.config.json (SiteUrl=$SiteUrl, WorkerSlots=$WorkerSlots)"
}

# ---- service registration ----
if (-not $SkipServiceRegistration -and -not $VerifyOnly) {
    $script:Stage = "service"
    $exe = Join-Path $InstallDir "Archive.Agent.exe"
    if (-not (Test-Path $exe)) { throw "Archive.Agent.exe not found: $exe" }
    $existing = sc.exe query $ServiceName 2>$null
    if ($LASTEXITCODE -eq 0) {
        Write-Step "service $ServiceName exists; stopping & deleting for re-register"
        sc.exe stop $ServiceName | Out-Null
        Start-Sleep -Seconds 3
        sc.exe delete $ServiceName | Out-Null
        Start-Sleep -Seconds 1
    }
    New-Service -Name $ServiceName -BinaryPathName "`"$exe`"" -StartupType Automatic -DisplayName "Archive Agent $siteKey" | Out-Null
    if ($ServiceAccount -ne "LocalSystem") {
        if ($ServicePassword) { sc.exe config $ServiceName obj= $ServiceAccount password= $ServicePassword | Out-Null }
        else { sc.exe config $ServiceName obj= $ServiceAccount | Out-Null }
        foreach ($target in @($InstallDir, (Join-Path $env:ProgramData "ArchiveAgent"))) {
            New-Item -ItemType Directory -Force -Path $target | Out-Null
            icacls $target /grant "${ServiceAccount}:(OI)(CI)M" | Out-Null
        }
    }
    sc.exe failure $ServiceName reset= 86400 actions= restart/30000/restart/60000/restart/120000 | Out-Null
    sc.exe failureflag $ServiceName 1 | Out-Null
    Write-Step "registered service $ServiceName (SCM restart-on-failure enabled)"

    $script:Stage = "verify"
    sc.exe start $ServiceName | Out-Null
    Start-Sleep -Seconds 8
    $state = (sc.exe query $ServiceName | Select-String "STATE" | Select-Object -First 1).ToString()
    Write-Step "service state: $state"
    if ($state -notmatch "RUNNING") {
        Start-Sleep -Seconds 10
        $state = (sc.exe query $ServiceName | Select-String "STATE" | Select-Object -First 1).ToString()
        if ($state -notmatch "RUNNING") { throw "service $ServiceName did not reach RUNNING; check logs under $InstallDir" }
    }
    Write-Host "DEPLOYED: $ServiceName is RUNNING (site=$SiteUrl, install=$InstallDir)"
} elseif ($VerifyOnly) {
    $script:Stage = "verify"
    # sc query 对不存在的服务无 stdout（错误进 stderr 被吞）→ 管道结果可能为 $null，直接 .ToString() 会 crash
    $state = sc.exe query $ServiceName 2>$null | Select-String "STATE" | Select-Object -First 1
    $stateText = if ($null -ne $state) { $state.ToString() } else { "" }
    if ($LASTEXITCODE -eq 0 -and $stateText -match "RUNNING") {
        Write-Host "VERIFY-ONLY PASS: $ServiceName is RUNNING (install=$InstallDir)"
    } else {
        Write-Host "VERIFY-ONLY: $ServiceName not running (state=$stateText) - check config or run full deploy"
    }
    # optional center heartbeat observation (only when center is reachable)
    try {
        $mon = Invoke-RestMethod -Uri "$CenterBaseUrl/api/archive/agents/monitor" -TimeoutSec 10
        $me = $mon.agents | Where-Object { $_.agentId -eq $AgentId }
        if ($me) { Write-Host "VERIFY-ONLY: center registered agent=$AgentId site=$($me.siteUrl) status=$($me.status)" }
        else { Write-Host "VERIFY-ONLY: center has no heartbeat for agent=$AgentId yet (check Token/SiteUrl/network)" }
    } catch { Write-Host "VERIFY-ONLY: center monitor unreachable ($($_.Exception.Message)); skipped heartbeat observation" }
} else {
    Write-Step "service registration skipped (-SkipServiceRegistration); files ready at $InstallDir"
}
