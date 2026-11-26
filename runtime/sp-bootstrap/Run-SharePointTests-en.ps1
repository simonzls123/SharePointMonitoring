[CmdletBinding()]
param(
    [string]$ShareRoot = "C:\Users\User\Documents\sharefolder",
    [string]$CenterApiUrl = "http://192.0.2.9:5577",
    [int]$AgentRunSeconds = 30
)

$ErrorActionPreference = "Continue"
$results = Join-Path $ShareRoot "results"
New-Item $results -ItemType Directory -Force | Out-Null

function Log([string]$msg) {
    $line = "[$([DateTime]::UtcNow.ToString('o'))] $msg"
    Write-Host $line
    Add-Content -Path (Join-Path $results "bootstrap.log") -Value $line -Encoding UTF8
}

Log "PSVersion=$($PSVersionTable.PSVersion) Edition=$($PSVersionTable.PSEdition) Is64=$([Environment]::Is64BitProcess)"
Log "Host=$env:COMPUTERNAME User=$env:USERDOMAIN\$env:USERNAME"

# 1. Prerequisite check
Log "===== 1. Prerequisite check ====="
try {
    $prereq = & (Join-Path $ShareRoot "Test-SharePointPrerequisites-en.ps1") 2>&1 | Out-String
    $prereq | Out-File (Join-Path $results "01-prereq.json") -Encoding UTF8
    Log "Prereq result written"
} catch {
    Log "Prereq failed: $($_.Exception.Message)"
}

# 2. Inventory collection
Log "===== 2. Inventory ====="
try {
    $inv = & (Join-Path $ShareRoot "Collect-SharePointInventory-en.ps1") 2>&1 | Out-String
    $inv | Out-File (Join-Path $results "02-inventory.json") -Encoding UTF8
    Log "Inventory written"
} catch {
    Log "Inventory failed: $($_.Exception.Message)"
}

# 3. Archive.Agent console mode
Log "===== 3. Archive.Agent ====="
$agentDir = Join-Path $ShareRoot "Archive.Agent"
$configPath = Join-Path $agentDir "archiveagent.config.json"
$config = [ordered]@{
    AgentId = "ARCHIVE-AGENT-SP207"
    CenterBaseUrl = $CenterApiUrl
    Token = "demo-agent-token"
    Version = "1.0.0"
    PollIntervalSeconds = 5
    LeaseSeconds = 300
    StorageRoot = "C:\ProgramData\ArchiveAgent\store"
    SharePointRoot = "C:\ProgramData\ArchiveAgent\sp-sim"
    MaxBytesPerSecond = 0
    MaxRetries = 3
}
$config | ConvertTo-Json | Out-File $configPath -Encoding UTF8
Log "Archive.Agent config written"

# Test reachability of center API first
try {
    $resp = Invoke-WebRequest -Uri "$CenterApiUrl/api/dashboard/overview" -UseBasicParsing -TimeoutSec 10
    Log "Center API reachable: $($resp.StatusCode)"
} catch {
    Log "Center API NOT reachable: $($_.Exception.Message)"
}

$agentLog = Join-Path $results "03-agent-output.log"
$agentErr = Join-Path $results "03-agent-err.log"
$agentExe = Join-Path $agentDir "Archive.Agent.exe"
if (-not (Test-Path $agentExe)) {
    Log "Missing $agentExe"
} else {
    Log "Starting Archive.Agent console for $AgentRunSeconds seconds"
    $proc = Start-Process -FilePath $agentExe -ArgumentList "console" -WorkingDirectory $agentDir -RedirectStandardOutput $agentLog -RedirectStandardError $agentErr -PassThru -NoNewWindow
    Start-Sleep -Seconds $AgentRunSeconds
    if (-not $proc.HasExited) {
        Log "Stopping Archive.Agent PID=$($proc.Id)"
        try { Stop-Process -Id $proc.Id -Force } catch { }
    }
    Log "Archive.Agent exit code: $($proc.ExitCode)"
}

Log "===== DONE ====="
Get-ChildItem $results | Select-Object Name, Length, LastWriteTime | Out-File (Join-Path $results "00-summary.txt") -Encoding UTF8
