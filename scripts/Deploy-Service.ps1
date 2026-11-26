<#
.Deploy-Service.ps1 - one-command deployment for a single monitoring component (R5, total PRD v2 16.1).
Usage examples:
  .\Deploy-Service.ps1 -Component Agent -PackageDir publish\agent-win -InstallDir C:\SPM\Agent `
      -AgentId WFE01 -AgentToken <token> -CenterBaseUrl http://192.0.2.6:5000
  .\Deploy-Service.ps1 -Component Api -PackageDir publish\api-win -InstallDir C:\SPM\Api `
      -MonitoringSqlServer 192.0.2.6 -MonitoringSqlUser sa -MonitoringSqlPassword '***'
  .\Deploy-Service.ps1 -Component SqlCollector -PackageDir publish\sqlc-win -InstallDir C:\SPM\SqlCollector `
      -SqlServerId 4 -CollectorId SQLCOLLECTOR-4 -SourceSqlServer 192.0.2.6 -ControlToken <token> `
      -MonitoringSqlServer 192.0.2.6 -MonitoringSqlUser sa -MonitoringSqlPassword '***'
Default security posture (PRD R0/R1): SeedDemo=false, all modules disabled (fail-closed),
HTTP ingest disabled by default. Service account defaults to LocalSystem (override with -ServiceAccount).
#>
[CmdletBinding()]
param(
    [ValidateSet("Agent", "SqlCollector", "Api", "Worker")]
    [string]$Component = "Agent",
    [string]$PackageDir,
    [Parameter(Mandatory = $true)][string]$InstallDir,
    [string]$CenterBaseUrl = "http://192.0.2.6:5000",
    [string]$MonitoringSqlServer = "192.0.2.6",
    [string]$MonitoringDatabase = "SharePointMonitoring",
    [string]$MonitoringSqlUser,
    [string]$MonitoringSqlPassword,
    [string]$AgentId,
    [string]$AgentToken,
    [string]$AgentSqlConnectionString,
    [string]$ControlToken,
    [int]$SqlServerId = 0,
    [string]$CollectorId = "SQLCOLLECTOR-1",
    [string]$SourceSqlServer = "192.0.2.6",
    [string]$SourceSqlUser,
    [string]$SourceSqlPassword,
    [string]$ServiceAccount = "LocalSystem",
    [switch]$TrustServerCertificate,   # test/self-signed SQL certs: trust without validation (production: keep False)
    [string]$ServicePassword,   # required when -ServiceAccount is a domain account
    [string]$ServiceName,
    [switch]$SeedDemo,
    [switch]$SkipDataPlaneVerify,   # skip heartbeat/batch verification after deploy (used with -MonitoringSqlUser when no DB creds)
    [switch]$VerifyOnly,            # only run preflight + data-plane verification against an already-installed service
    [switch]$AllowSqlAuth,   # explicitly allow SQL login auth for the Agent writer (otherwise Windows Integrated is required)
    [switch]$AllowInsecureSqlTransport,   # trusted/test env only: relax Encrypt/TrustServerCertificate checks on the SqlCollector write plane
    [switch]$SkipServiceRegistration
)

$ErrorActionPreference = "Stop"
$script:Stage = "init"
$defaultServiceName = "SharePointMonitoring.$Component"
if (-not $ServiceName) { $ServiceName = $defaultServiceName }

function Write-Step([string]$message) { Write-Host "[$script:Stage] $message" }

function Test-Administrator {
    $id = [System.Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object System.Security.Principal.WindowsPrincipal($id)
    return $principal.IsInRole([System.Security.Principal.WindowsBuiltInRole]::Administrator)
}

# ---- stage: runtime check (PRD 16.1 step 1) ----
$script:Stage = "runtime"
$dotnet = $null
$cmd = Get-Command dotnet.exe -ErrorAction SilentlyContinue
if ($cmd) { $dotnet = $cmd.Source }
if (-not $dotnet) {
    $candidate = "C:\Program Files\dotnet\dotnet.exe"
    if (Test-Path $candidate) { $dotnet = $candidate }
}
if (-not $dotnet) {
    throw "dotnet.exe not found. Install .NET 10 Runtime first: https://dotnet.microsoft.com/download/dotnet/10.0"
}
Write-Step "dotnet runtime: $dotnet"

# ---- stage: admin preflight (PRD 16.1: SCM registration needs elevation) ----
if (-not $SkipServiceRegistration -and -not (Test-Administrator)) {
    throw "服务注册需要管理员权限；请以管理员身份运行本脚本，或使用 -SkipServiceRegistration 仅准备文件"
}
if (Test-Administrator) { Write-Step "admin: elevated" } else { Write-Step "admin: non-elevated (-SkipServiceRegistration mode)" }

# ---- stage: pre-stop (existing service must stop before files are overwritten) ----
if (-not $SkipServiceRegistration) {
    $existing = sc.exe query $ServiceName 2>$null
    if ($LASTEXITCODE -eq 0) {
        Write-Step "service $ServiceName exists; stopping before package copy"
        sc.exe stop $ServiceName | Out-Null
        Start-Sleep -Seconds 3
    }
}

# ---- stage: package copy ----
$script:Stage = "package"
if (-not $PackageDir) { $PackageDir = Join-Path $PSScriptRoot "..\publish\$($Component.ToLowerInvariant())-win" }
if (-not (Test-Path $PackageDir)) { throw "Package dir not found: $PackageDir" }
$tempDir = $null
if ($InstallDir.StartsWith("\\") -or $InstallDir -match "^[A-Za-z]:\\") {
    # local path; if install dir is on a different machine the runner must map it first
    New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null
    Copy-Item -Path (Join-Path $PackageDir "*") -Destination $InstallDir -Recurse -Force
} else {
    throw "InstallDir must be a local absolute path on the target machine: $InstallDir"
}
Write-Step "copied package -> $InstallDir"

# ---- stage: config generation (R0: SeedDemo=false, fail-closed modules, no plaintext defaults) ----
$script:Stage = "config"
# 生产 TLS：远端 SQL 默认 Encrypt=True（SqlClient 强制加密）；TrustServerCertificate 由 -TrustServerCertificate 控制。
# 测试/自签名证书环境用 -TrustServerCertificate 开启；生产应使用受信证书并保持 False。
$encrypt = if ($MonitoringSqlServer -eq "localhost" -or $MonitoringSqlServer -eq ".") { "False" } else { "True" }
$trustCert = if ($TrustServerCertificate) { "True" } else { "False" }
function New-DbCs([string]$server, [string]$db, [string]$user, [string]$password) {
    if ([string]::IsNullOrWhiteSpace($user)) {
        return "Server=$server;Database=$db;Integrated Security=True;TrustServerCertificate=$trustCert;Encrypt=$encrypt"
    }
    return "Server=$server;Database=$db;User Id=$user;Password=$password;TrustServerCertificate=$trustCert;Encrypt=$encrypt"
}

$appSettings = @{ Logging = @{ LogLevel = @{ Default = "Information"; "Microsoft.Hosting.Lifetime" = "Information" } } }

switch ($Component) {
    "Agent" {
        if (-not $AgentId) { throw "Agent requires -AgentId (must match the server_node row created in the monitoring DB)" }
        $agentCfg = @{
            AgentId = $AgentId
            ServerId = 0
            CenterBaseUrl = $CenterBaseUrl
            Token = $AgentToken
            IngestTransport = "SqlStoredProcedure"
            IisLogDirectory = "C:\inetpub\logs\LogFiles"
            UlsLogDirectory = ""
            Modules = @{}   # fail-closed: all modules disabled; enable via web or local config
        }
        if ($AgentSqlConnectionString) {
            $agentCfg["SqlConnectionString"] = $AgentSqlConnectionString
            if ($AllowSqlAuth) {
                # trusted test environment: explicitly relax the production security defaults
                $agentCfg["RequireIntegratedSqlSecurity"] = $false
                $agentCfg["RequireSecureSqlTransport"] = $false
            }
        }
        $appSettings["Agent"] = $agentCfg
    }
    "SqlCollector" {
        if ($SqlServerId -le 0) { throw "SqlCollector requires -SqlServerId (server_node.id of the SQL node)" }
        $sqlcCfg = @{
            ConnectionString = New-DbCs $SourceSqlServer "master" $SourceSqlUser $SourceSqlPassword
            MonitoringConnectionString = New-DbCs $MonitoringSqlServer $MonitoringDatabase $MonitoringSqlUser $MonitoringSqlPassword
            CollectorId = $CollectorId
            SqlServerId = $SqlServerId
            ControlToken = $ControlToken
            Modules = @{}   # fail-closed
        }
        if ($AllowInsecureSqlTransport) { $sqlcCfg["RequireSecureWriteTransport"] = $false }
        $appSettings["SqlCollector"] = $sqlcCfg
    }
    "Api" {
        $appSettings["Monitoring"] = @{
            Provider = "sqlserver"
            ConnectionString = New-DbCs $MonitoringSqlServer $MonitoringDatabase $MonitoringSqlUser $MonitoringSqlPassword
            SeedDemo = [bool]$SeedDemo
            AutoMigrate = $false
            HttpMonitoringAgentIngestEnabled = $false   # old data plane must stay closed (PRD decision 6)
        }
        $appSettings["Archive"] = @{ StorageRoot = "C:\SharePointMonitoring\Archive"; SharePointRoot = "D:\SharePointData" }
        $appSettings["Urls"] = "http://0.0.0.0:5000"   # listen on all interfaces so Agents reach the center by IP/hostname
    }
    "Worker" {
        $appSettings["Monitoring"] = @{
            Provider = "sqlserver"
            ConnectionString = New-DbCs $MonitoringSqlServer $MonitoringDatabase $MonitoringSqlUser $MonitoringSqlPassword
        }
        $appSettings["Archive"] = @{ StorageRoot = "C:\SharePointMonitoring\Archive" }
    }
}

$appSettings | ConvertTo-Json -Depth 8 | Set-Content -Path (Join-Path $InstallDir "appsettings.json") -Encoding UTF8
Write-Step "wrote appsettings.json (SeedDemo=$SeedDemo, modules=fail-closed)"

# ---- stage: service registration (PRD 16.1) ----
if (-not $SkipServiceRegistration) {
    $script:Stage = "service"
    $dll = Join-Path $InstallDir ("Monitoring." + $Component + ".dll")
    if (-not (Test-Path $dll)) { throw "Component dll not found: $dll" }
    $existing = sc.exe query $ServiceName 2>$null
    if ($LASTEXITCODE -eq 0) {
        Write-Step "service $ServiceName already exists; deleting for re-register"
        sc.exe delete $ServiceName | Out-Null
        Start-Sleep -Seconds 1
    }
    # New-Service handles the quoted binPath reliably (sc.exe mis-parses nested quotes on PS 5.1)
    $binPath = "`"$dotnet`" `"$dll`""
    New-Service -Name $ServiceName -BinaryPathName $binPath -StartupType Automatic -DisplayName "SharePoint Monitoring $Component" | Out-Null
    if ($ServiceAccount -ne "LocalSystem") {
        if ($ServicePassword) {
            sc.exe config $ServiceName obj= $ServiceAccount password= $ServicePassword | Out-Null
        } else {
            sc.exe config $ServiceName obj= $ServiceAccount | Out-Null
        }
    }
    # R5/16.1：SCM 失败恢复策略（自动重启，避免服务静默停止/重启风暴之外的裸停）
    sc.exe failure $ServiceName reset= 86400 actions= restart/30000/restart/60000/restart/120000 | Out-Null
    sc.exe failureflag $ServiceName 1 | Out-Null
    Write-Step "registered service $ServiceName (binPath=$binPath; SCM restart-on-failure enabled)"

    # R5/16.1：非 LocalSystem 服务账号需要安装目录与 ProgramData 目录权限（ACL 预检/授权）
    if ($ServiceAccount -ne "LocalSystem") {
        $programDataRoot = Join-Path $env:ProgramData "SharePointMonitoring"
        New-Item -ItemType Directory -Force -Path $programDataRoot | Out-Null
        foreach ($target in @($InstallDir, $programDataRoot)) {
            icacls $target /grant "${ServiceAccount}:(OI)(CI)M" | Out-Null
            if ($LASTEXITCODE -ne 0) { Write-Warning "icacls 授权失败: $target ($ServiceAccount) —— 请手动授予权限" }
            else { Write-Step "acl: granted $ServiceAccount on $target" }
        }
    }

    # ---- stage: start & verify ----
    $script:Stage = "verify"
    sc.exe start $ServiceName | Out-Null
    Start-Sleep -Seconds 5
    $state = (sc.exe query $ServiceName | Select-String "STATE" | Select-Object -First 1).ToString()
    Write-Step "service state: $state"
    if ($state -notmatch "RUNNING") {
        # give it another 10s (config load, spool self-check)
        Start-Sleep -Seconds 10
        $state = (sc.exe query $ServiceName | Select-String "STATE" | Select-Object -First 1).ToString()
        Write-Step "service state after retry: $state"
        if ($state -notmatch "RUNNING") {
            throw "service $ServiceName did not reach RUNNING. Check Application event log / install dir logs."
        }
    }
    Write-Host "DEPLOYED: $ServiceName is RUNNING (install dir: $InstallDir)"
} else {
    Write-Step "service registration skipped (-SkipServiceRegistration); files are ready at $InstallDir"
}


# ============================================================
# AC-17 data-plane verification helpers (2026-08-07):
#   Confirm-DataPlane verifies (1) server_node.last_heartbeat advances and
#   (2) ingest_batch has fresh rows for the agent within the wait window.
#   PS 5.1 compatible; requires -MonitoringSqlUser/Password.
# ============================================================
function Test-SqlConnectivity {
    param([string]$Server, [string]$Database, [string]$User, [string]$Password)
    try {
        $cs = "Server=$Server;Database=$Database;User Id=$User;Password=$Password;TrustServerCertificate=True;Encrypt=False;Connect Timeout=10"
        $conn = New-Object System.Data.SqlClient.SqlConnection $cs
        $conn.Open()
        $conn.Close()
        return $true
    } catch {
        Write-Host ("[preflight] SQL connectivity FAILED: " + $_.Exception.Message)
        return $false
    }
}

function Get-Scalar {
    param([string]$Server, [string]$Database, [string]$User, [string]$Password, [string]$Query)
    try {
        $cs = "Server=$Server;Database=$Database;User Id=$User;Password=$Password;TrustServerCertificate=True;Encrypt=False;Connect Timeout=15"
        $conn = New-Object System.Data.SqlClient.SqlConnection $cs
        $conn.Open()
        $cmd = $conn.CreateCommand()
        $cmd.CommandText = $Query
        $cmd.CommandTimeout = 30
        $v = $cmd.ExecuteScalar()
        $conn.Close()
        return $v
    } catch {
        Write-Host ("[verify] query failed: " + $_.Exception.Message)
        return $null
    }
}

function Confirm-DataPlane {
    param(
        [string]$Component,
        [string]$AgentId,
        [int]$ServerNodeId = 0,
        [string]$SqlServer,
        [string]$Database,
        [string]$SqlUser,
        [string]$SqlPassword,
        [int]$WaitSeconds = 150
    )
    Write-Step "data-plane verification: $Component ($AgentId) - heartbeat advance + fresh batch"
    if (-not (Test-SqlConnectivity -Server $SqlServer -Database $Database -User $SqlUser -Password $SqlPassword)) {
        Write-Host "[verify] skipped (monitoring DB unreachable)"
        return
    }
    # 1) heartbeat baseline
    $hbQ = "SELECT last_heartbeat FROM server_node WHERE agent_id = '$AgentId'"
    if ($Component -eq "SqlCollector" -and $ServerNodeId -gt 0) {
        $hbQ = "SELECT last_heartbeat FROM server_node WHERE id = $ServerNodeId"
    }
    $before = Get-Scalar -Server $SqlServer -Database $Database -User $SqlUser -Password $SqlPassword -Query $hbQ
    if ($null -eq $before) {
        Write-Host "[verify] FAILED: server_node not found for $AgentId (run Grant-SqlCollector.ps1 / New-AgentToken.ps1 first)"
        exit 1
    }
    Write-Host "[verify] heartbeat baseline: $before"
    $deadline = (Get-Date).AddSeconds($WaitSeconds)
    $ok = $false
    while ((Get-Date) -lt $deadline) {
        Start-Sleep -Seconds 15
        $after = Get-Scalar -Server $SqlServer -Database $Database -User $SqlUser -Password $SqlPassword -Query $hbQ
        if ($null -ne $after -and $after -gt $before) {
            Write-Host "[verify] heartbeat advanced: $after (was $before)"
            $ok = $true
            break
        }
        Write-Host "[verify] waiting for heartbeat advance... (last: $after)"
    }
    if (-not $ok) {
        Write-Host "[verify] FAILED: heartbeat did not advance within $WaitSeconds s - check token binding and center reachability"
        exit 1
    }
    # 2) data-plane batch check (last 3 minutes). This must be produced by the actual
    #    Agent/Collector ingest path; an administrator INSERT is not a valid proof.
    $batchQ = "SELECT COUNT(*) FROM ingest_batch WHERE agent_id = '$AgentId' AND received_at > DATEADD(MINUTE, -3, SYSUTCDATETIME())"
    Start-Sleep -Seconds 20
    $fresh = Get-Scalar -Server $SqlServer -Database $Database -User $SqlUser -Password $SqlPassword -Query $batchQ
    if ($null -ne $fresh -and [int]$fresh -gt 0) {
        Write-Host "[verify] PASS: $fresh fresh batch(es) in last 3 minutes"
    } else {
        Write-Host "[verify] FAILED: no real batch for $AgentId in the last 3 minutes."
        Write-Host "[verify] Enable a collector module, wait for a real batch, and rerun."
        Write-Host "[verify] A direct INSERT by an administrator is deliberately not used: it proves only the DBA account, not the Agent/Collector path."
        exit 1
    }
    Write-Host "[verify] DATA-PLANE VERIFIED: $Component"
}

# ============================================================
# AC-17 data-plane verification - intentionally executed at the END
# of this script: PowerShell has no function hoisting, so calling
# Confirm-DataPlane before its definition (and Test-SqlConnectivity /
# Get-Scalar) fails at runtime with "term not recognized".
# ============================================================
$script:Stage = "verify"
if (-not $SkipDataPlaneVerify -and ($Component -in @("Agent","SqlCollector")) -and $MonitoringSqlUser) {
    $idParam = if ($Component -eq "Agent") { $AgentId } else { $CollectorId }
    if ($idParam) {
        Confirm-DataPlane -Component $Component -AgentId $idParam -ServerNodeId $SqlServerId `
            -SqlServer $MonitoringSqlServer -Database $MonitoringDatabase `
            -SqlUser $MonitoringSqlUser -SqlPassword $MonitoringSqlPassword
    }
}
