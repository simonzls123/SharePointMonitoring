<#
.SYNOPSIS
统一安装器：Center / WfeAgent / SqlCollector / FarmInventory 的预检、并排升级、验收和回滚。

.DESCRIPTION
拓扑文件可保存节点、角色，以及直接写入 JSON 的现有 SQL 和可选服务账号凭据。
旧版 passwordEnv/connectionStringEnv 仅为兼容已有部署而保留。
Center 切换专用 IIS 站点物理目录；Windows 服务使用版本目录并保存上一版 ImagePath；
FarmInventory 切换现有计划任务 action。每种角色都在新数据验收后提交状态。

.EXAMPLE
.\Install-MonitoringRole.ps1 -Action Preflight -Role Center -TopologyPath .\deploy\topology.json
.\Install-MonitoringRole.ps1 -Action Upgrade -Role WfeAgent -TopologyPath .\deploy\topology.json `
  -PackageDir C:\SharePointMonitoring\_build\agent-20261018-1200 -Version 1.2.0
#>
[CmdletBinding()]
param(
    [ValidateSet('Preflight', 'Install', 'Upgrade', 'Rollback', 'Verify')]
    [string]$Action = 'Preflight',
    [ValidateSet('Center', 'Worker', 'WfeAgent', 'SqlCollector', 'FarmInventory')]
    [string]$Role = 'Center',
    [string]$TopologyPath,
    [string]$PackageDir,
    [string]$ReleaseRoot,
    [string]$Version,
    [string]$NodeName = $env:COMPUTERNAME,
    [string]$ConfigPath,
    [string]$InstallRoot = 'C:\SharePointMonitoring',
    [string]$ReportPath = 'C:\ProgramData\SharePointMonitoring\InstallState\last-report.json',
    [string]$SecretsPath = 'C:\SharePointMonitoring\deployment-secrets.json',
    [int]$VerifyTimeoutSeconds = 120,
    [switch]$ReuseExistingRelease
)

$ErrorActionPreference = 'Stop'
$script:serviceVerified = $false
. (Join-Path $PSScriptRoot 'MonitoringRelease.Common.ps1')
. (Join-Path $PSScriptRoot 'MonitoringRelease.Roles.ps1')
$script:verifySinceUtc=$null
$deploymentLock=$null
$deploymentLockHeld=$false
$InstallRoot = [IO.Path]::GetFullPath($InstallRoot).TrimEnd('\')
if ($ReleaseRoot -and $PackageDir) { throw 'Use either ReleaseRoot or PackageDir' }
if ($ReleaseRoot) { $PackageDir = Resolve-MonitoringChildPath $ReleaseRoot $Role }
if ($PackageDir -and $Action -in @('Install','Upgrade','Preflight')) {
    $packageManifest = Test-MonitoringPackage -PackageDir $PackageDir -ExpectedVersion $Version
    if (-not $Version) { $Version = $packageManifest.version }
}
if ($Action -in @('Install','Upgrade') -and $Version -notmatch '^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$') {
    throw 'A safe release Version is required'
}
if ($ReuseExistingRelease -and $Action -ne 'Upgrade') {
    throw '-ReuseExistingRelease is supported only with Action=Upgrade'
}
$checks = New-Object System.Collections.Generic.List[object]
$stateRoot = 'C:\ProgramData\SharePointMonitoring\InstallState'
$statePath = Join-Path $stateRoot ("current-{0}.json" -f $Role.ToLowerInvariant())
New-Item -ItemType Directory -Path $stateRoot -Force | Out-Null

function Add-Check([string]$name, [bool]$pass, [string]$detail, [string]$severity = 'required') {
    $checks.Add([pscustomobject]@{ name = $name; pass = $pass; severity = $severity; detail = $detail })
}
function Write-Report([string]$status) {
    $dir = Split-Path -Parent $ReportPath
    if ($dir) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
    [pscustomobject]@{
        status = $status
        action = $Action
        role = $Role
        node = $NodeName
        version = $Version
        checkedAtUtc = [DateTime]::UtcNow.ToString('o')
        checks = $checks.ToArray()
    } | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $ReportPath -Encoding UTF8
}
function Resolve-Secret([string]$envName) {
    if ([string]::IsNullOrWhiteSpace($envName)) { return $null }
    return Resolve-MonitoringSecretValue -SecretsPath $SecretsPath -Name $envName -Required
}
function Read-ServicePassword([string]$envName, [string]$account) {
    $password = if ($topology -and $topology.serviceAccount -and $topology.serviceAccount.password) {
        [string]$topology.serviceAccount.password
    } elseif ($envName) {
        Resolve-Secret $envName
    } else {
        $null
    }
    if (-not [string]::IsNullOrWhiteSpace($password)) { return $password }
    if (-not [Environment]::UserInteractive) {
        throw "缺少服务账号 $account 的口令；请在 '$SecretsPath' 中填写 '$envName'，或在权限已设置的本机交互式运行"
    }
    $secure = Read-Host "请输入服务账号 $account 的口令" -AsSecureString
    $bstr = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($secure)
    try {
        return [Runtime.InteropServices.Marshal]::PtrToStringBSTR($bstr)
    } finally {
        [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($bstr)
    }
}
function Get-Topology {
    if ([string]::IsNullOrWhiteSpace($TopologyPath)) { throw '-TopologyPath 必填' }
    if (-not (Test-Path -LiteralPath $TopologyPath)) { throw "拓扑文件不存在：$TopologyPath" }
    return Get-Content -LiteralPath $TopologyPath -Raw | ConvertFrom-Json
}
function Get-Node($topology) {
    $node = @($topology.nodes) | Where-Object {
        $_.name -ieq $NodeName -or $_.address -ieq $NodeName
    } | Select-Object -First 1
    if (-not $node) { throw "拓扑中找不到节点 $NodeName" }
    if (@($node.roles) -notcontains $Role) { throw "节点 $NodeName 未分配角色 $Role" }
    return $node
}
function Test-CenterBootstrapOnly($topology) {
    if ($Role -ne 'Center' -or -not (Get-Module -ListAvailable -Name WebAdministration)) {
        return $false
    }
    Import-Module WebAdministration
    $siteName = if ($topology.centerIis.siteName) { $topology.centerIis.siteName } else { 'SharePointMonitoring' }
    $site = Get-Website -Name $siteName -ErrorAction SilentlyContinue
    if (-not $site) { return $false }
    $physicalPath = [Environment]::ExpandEnvironmentVariables([string]$site.PhysicalPath)
    return ((Test-Path -LiteralPath (Join-Path $physicalPath 'appsettings.json') -PathType Leaf) -and
        -not (Test-Path -LiteralPath (Join-Path $physicalPath 'web.config') -PathType Leaf) -and
        -not (Test-Path -LiteralPath (Join-Path $physicalPath 'wwwroot\index.html') -PathType Leaf))
}
function Test-SqlConnection($topology, [switch]$AllowEmptySchema) {
    if (-not (Get-Command New-Object)) { return $false }
    $sql = $topology.monitoringSql
    $cs = Resolve-Secret $sql.connectionStringEnv
    if (-not $cs) {
        $builder = New-Object System.Data.SqlClient.SqlConnectionStringBuilder
        $builder['Data Source'] = [string]$sql.server
        $builder['Initial Catalog'] = [string]$sql.database
        $builder['Encrypt'] = $true
        $builder['TrustServerCertificate'] = ($sql.trustServerCertificate -eq $true)
        $builder['Connect Timeout'] = 10
        if (-not [string]::IsNullOrWhiteSpace([string]$sql.username) -and
            -not [string]::IsNullOrWhiteSpace([string]$sql.password)) {
            $builder['Integrated Security'] = $false
            $builder['User ID'] = [string]$sql.username
            $builder['Password'] = [string]$sql.password
        } else {
            $builder['Integrated Security'] = $true
        }
        $cs = $builder.ConnectionString
    }
    try {
        $conn = New-Object System.Data.SqlClient.SqlConnection $cs
        $conn.Open()
        $cmd = $conn.CreateCommand()
        $cmd.CommandText = if (($Role -eq 'Center' -and $Action -in @('Install','Preflight')) -or $AllowEmptySchema) { 'SELECT 1' } else { @"
SELECT CASE WHEN OBJECT_ID(N'ingest.usp_ingest_sql_collector_batch_v1',N'P') IS NOT NULL
             AND OBJECT_ID(N'ingest.usp_ingest_server_perf_advanced_v1',N'P') IS NOT NULL
             AND OBJECT_ID(N'dbo.capacity_hourly',N'U') IS NOT NULL
             AND OBJECT_ID(N'dbo.availability_probe_target',N'U') IS NOT NULL
        THEN 1 ELSE 0 END
"@
        }
        $ok = [int]$cmd.ExecuteScalar() -eq 1
        return $ok
    } catch {
        Write-Host "SQL 预检失败：$($_.Exception.Message)"
        return $false
    } finally { if ($conn) { $conn.Dispose() } }
}
function Verify-DataPlane($topology, $node) {
    if ($Role -eq 'Center') {
        $deadline = (Get-Date).AddSeconds($VerifyTimeoutSeconds)
        do {
            try {
                $health = Invoke-RestMethod -Uri "$($topology.centerBaseUrl.TrimEnd('/'))/api/health/full" `
                    -Headers @{ 'X-User' = 'installer'; 'X-Role' = 'SystemAdmin' } -TimeoutSec 20
                $db = @($health.components) | Where-Object { $_.name -eq 'database' } | Select-Object -First 1
                $schema = @($health.components) | Where-Object { $_.name -eq 'schema' } | Select-Object -First 1
                $schemaOk=$schema.status -eq 'PASS'
                if ($packageManifest -and $packageManifest.schemaVersion) {
                    $schemaOk=$schemaOk -and $health.schema -match ('^'+[regex]::Escape([string]$packageManifest.schemaVersion)+'_')
                }
                if ($db.status -eq 'PASS' -and $schemaOk) {
                    $page=Invoke-WebRequest -Uri "$($topology.centerBaseUrl.TrimEnd('/'))/" -UseBasicParsing -TimeoutSec 20
                    if ($page.StatusCode -eq 200 -and $page.Content -match '<div id="app"') {
                        if ($topology.centerIis.enableWindowsAuthentication -eq $true -and $Action -ne 'Rollback') {
                            $diagnostics=Invoke-RestMethod -Uri "$($topology.centerBaseUrl.TrimEnd('/'))/api/process-activity/latest?serverId=0" -UseDefaultCredentials -TimeoutSec 20
                            if ($diagnostics.serverId -ne 0) { throw 'Authenticated diagnostic endpoint returned an unexpected response' }
                        }
                        return $true
                    }
                }
                Write-Host "Center 验收等待：database=$($db.status), schema=$($schema.status)"
            } catch { Write-Host "Center 验收请求失败：$($_.Exception.Message)" }
            Start-Sleep -Seconds 5
        } while ((Get-Date) -lt $deadline)
        return $false
    }
    if ($Role -eq 'Worker') {
        $deadline = (Get-Date).AddSeconds($VerifyTimeoutSeconds)
        do {
            try {
                $health = Invoke-RestMethod -Uri "$($topology.centerBaseUrl.TrimEnd('/'))/api/health/full" `
                    -Headers @{ 'X-User' = 'installer'; 'X-Role' = 'SystemAdmin' } -TimeoutSec 20
                $worker = @($health.components) | Where-Object { $_.name -eq 'worker' } | Select-Object -First 1
                # SQL datetime values are UTC but JSON may omit the offset. Never
                # interpret those timestamps using the installer's local zone.
                $workerSeen = $null
                if ($worker.lastSeenUtc) {
                    $raw = [string]$worker.lastSeenUtc
                    $iso = if ($raw -match '(?:Z|[+-]\d{2}:\d{2})$') { $raw } else { $raw + 'Z' }
                    $workerSeen = [datetimeoffset]::Parse($iso).UtcDateTime
                }
                if ($worker -and $worker.status -eq 'PASS' -and
                    (-not $script:verifySinceUtc -or ($workerSeen -and $workerSeen -ge $script:verifySinceUtc))) { return $true }
                Write-Host "Worker 验收等待：$($worker.status) $($worker.detail)"
            } catch { Write-Host "Worker 验收请求失败：$($_.Exception.Message)" }
            Start-Sleep -Seconds 5
        } while ((Get-Date) -lt $deadline)
        return $false
    }
    if ($Role -eq 'FarmInventory') {
        $deadline = (Get-Date).AddSeconds($VerifyTimeoutSeconds)
        do {
            try {
                # The API stores the authenticated token's CollectorId, which
                # can differ from Access.Collector's configured display ID.
                # Resolve the exact host and require its fresh persisted data.
                $agents=Invoke-RestMethod -Uri "$($topology.centerBaseUrl.TrimEnd('/'))/api/agents" -TimeoutSec 15
                $hosts=@($agents.items | Where-Object {
                    if ($node.agentId) { $_.agentId -eq $node.agentId } else { $_.serverName -eq $node.name }
                })
                if ($hosts.Count -ne 1) { throw 'Farm host must resolve to exactly one registered server node' }
                $hostId=$hosts[0].id
                $snapshots = Invoke-RestMethod -Uri "$($topology.centerBaseUrl.TrimEnd('/'))/api/capacity/sharepoint-health-snapshots?withinHours=1&serverId=$hostId" `
                    -Headers @{ 'X-User' = 'installer'; 'X-Role' = 'SystemAdmin' } -TimeoutSec 20
                $latest = @($snapshots.items) | Where-Object { $_.serverNodeId -eq $hostId } |
                    Sort-Object collectedAtUtc -Descending | Select-Object -First 1
                $age = if ($latest.collectedAtUtc) {
                    $raw = [string]$latest.collectedAtUtc
                    $iso = if ($raw -match '(?:Z|[+-]\d{2}:\d{2})$') { $raw } else { $raw + 'Z' }
                    ((Get-Date).ToUniversalTime() - [datetimeoffset]::Parse($iso).UtcDateTime).TotalMinutes
                } else { $null }
                $taskName=if ($topology.farmTaskName) { $topology.farmTaskName } else { 'AccessCollector' }
                $taskInfo=Get-ScheduledTaskInfo -TaskName $taskName -TaskPath '\'
                $taskFresh=$taskInfo.LastTaskResult -eq 0 -and (-not $script:verifySinceUtc -or
                    $taskInfo.LastRunTime.ToUniversalTime() -ge $script:verifySinceUtc.AddSeconds(-2))
                $snapshotFresh=$latest -and $age -le 15 -and (-not $script:verifySinceUtc -or
                    [datetimeoffset]::Parse($iso).UtcDateTime -ge $script:verifySinceUtc)
                # A fresh persisted snapshot proves the switched release executed.
                # The inventory/log pass may legitimately continue after publishing
                # that snapshot, so completion of the whole scheduled task is
                # diagnostic evidence rather than a data-plane admission gate.
                if ($snapshotFresh) {
                    Add-Check 'farm_snapshot' $true "serverId=$hostId age=$age taskCompletedFresh=$taskFresh"
                    return $true
                }
                Write-Host "FarmInventory 验收等待：serverId=$hostId age=$age snapshotFresh=$snapshotFresh taskFresh=$taskFresh"
            } catch { Write-Host "FarmInventory 验收请求失败：$($_.Exception.Message)" }
            Start-Sleep -Seconds 5
        } while ((Get-Date) -lt $deadline)
        return $false
    }
    $verifyAgentId = if ($Role -eq 'SqlCollector' -and $node.sqlAgentId) { $node.sqlAgentId } else { $node.agentId }
    if ([string]::IsNullOrWhiteSpace($verifyAgentId)) { return $false }
    $url = "$($topology.centerBaseUrl.TrimEnd('/'))/api/health/installation?agentId=$([uri]::EscapeDataString($verifyAgentId))&role=$Role"
    if ($script:verifySinceUtc) { $url += '&sinceUtc='+[uri]::EscapeDataString($script:verifySinceUtc.ToString('o')) }
    $deadline = (Get-Date).AddSeconds($VerifyTimeoutSeconds)
    do {
        try {
            $r = Invoke-RestMethod -Uri $url -Headers @{ 'X-User' = 'installer'; 'X-Role' = 'SystemAdmin' } -TimeoutSec 20
            if ($r.status -eq 'PASS' -and (-not $script:verifySinceUtc -or
                ($r.verifiedSinceUtc -and [datetimeoffset]::Parse($r.verifiedSinceUtc).UtcDateTime -ge $script:verifySinceUtc))) {
                return $true
            }
            Write-Host ("验收等待：{0} {1}" -f $r.status, (($r.checks | ForEach-Object { "$($_.name)=$($_.pass)" }) -join ', '))
        } catch { Write-Host "验收请求失败：$($_.Exception.Message)" }
        Start-Sleep -Seconds 5
    } while ((Get-Date) -lt $deadline)
    return $false
}
function Invoke-ServiceSwitch([string]$serviceName, [string]$dllName) {
    if ([string]::IsNullOrWhiteSpace($PackageDir)) { throw '-PackageDir 必填' }
    $release = Resolve-MonitoringChildPath $InstallRoot "releases\$Role\$Version"
    $reusingRelease = Test-Path -LiteralPath $release
    if ($reusingRelease) {
        if (-not $ReuseExistingRelease) { throw "Release directory already exists; use a new version or explicitly reuse it: $release" }
        $null=Test-MonitoringInstalledRelease -PackageDir $PackageDir -ReleaseDir $release
        Add-Check 'release_reused' $true "Existing immutable release hashes verified: $release"
    }
    $service = Get-Service -Name $serviceName -ErrorAction SilentlyContinue
    $reg = "HKLM:\SYSTEM\CurrentControlSet\Services\$serviceName"
    $oldImagePath = if ($service) { (Get-ItemProperty -LiteralPath $reg).ImagePath } else { $null }
    if (-not $reusingRelease) {
        New-Item -ItemType Directory -Path $release -Force | Out-Null
        & robocopy $PackageDir $release /E /NFL /NDL /NJH /NJS /NP | Out-Null
        if ($LASTEXITCODE -ge 8) { throw "复制发布包失败：$LASTEXITCODE" }
    }
    if ($oldImagePath -and -not $reusingRelease) {
        Copy-MonitoringConfiguration -SourceDirectory (Get-MonitoringServiceConfigurationDirectory $oldImagePath) -DestinationDirectory $release
    }
    if ($ConfigPath) {
        Copy-Item -LiteralPath $ConfigPath -Destination (Join-Path $release 'appsettings.json') -Force
    } elseif (-not $oldImagePath) {
        throw 'Fresh service installation requires a generated ConfigPath'
    }
    $dll = Join-Path $release $dllName
    if (-not (Test-Path -LiteralPath $dll)) { throw "发布包缺少 $dllName" }
    $dotnet = (Get-Command dotnet.exe -ErrorAction Stop).Source
    $newImagePath = '"{0}" "{1}"' -f $dotnet, $dll
    $requestedAccount=if ($topology.serviceAccount) { [string]$topology.serviceAccount.username } else { '' }
    $builtInRequested=$requestedAccount -in @('', 'LocalSystem', 'NT AUTHORITY\SYSTEM')
    $account=if ($builtInRequested) { $requestedAccount } elseif ($service) {
        (Get-CimInstance Win32_Service -Filter "Name='$serviceName'").StartName
    } else {
        $requestedAccount
    }
    if ($account -and $account -notin @('LocalSystem','NT AUTHORITY\SYSTEM')) {
        & icacls $release /grant "${account}:(OI)(CI)RX" | Out-Null
        if ($LASTEXITCODE -ne 0) { throw 'Cannot grant service file access' }
    }
    Protect-MonitoringConfiguration $release @($(if ($account -ne 'LocalSystem') { $account }))
    $pendingState = [pscustomobject]@{
        role = $Role
        version = $Version
        serviceName = $serviceName
        imagePath = $newImagePath
        previousImagePath = $oldImagePath
        switchedUtc = [DateTime]::UtcNow.ToString('o')
    }
    $pendingState | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath ($statePath + '.pending') -Encoding UTF8
    try {
        if (-not $service) {
            $account = $topology.serviceAccount.username
            if ([string]::IsNullOrWhiteSpace($account) -or $account -in @('LocalSystem', 'NT AUTHORITY\SYSTEM')) {
                New-Service -Name $serviceName -BinaryPathName $newImagePath -StartupType Automatic `
                    -DisplayName "SharePoint Monitoring $Role" | Out-Null
            } else {
                $passwordSecret = if ($topology.serviceAccount.passwordEnv) {
                    $topology.serviceAccount.passwordEnv
                } else {
                    'serviceAccount.password'
                }
                $password = Read-ServicePassword $passwordSecret $account
                $secure = ConvertTo-SecureString $password -AsPlainText -Force
                $credential = New-Object System.Management.Automation.PSCredential($account, $secure)
                New-Service -Name $serviceName -BinaryPathName $newImagePath -StartupType Automatic `
                    -DisplayName "SharePoint Monitoring $Role" -Credential $credential | Out-Null
                & icacls $release /grant "${account}:(OI)(CI)RX" | Out-Null
                & icacls 'C:\ProgramData\SharePointMonitoring' /grant "${account}:(OI)(CI)M" | Out-Null
            }
            & sc.exe failure $serviceName reset= 86400 actions= restart/30000/restart/60000/restart/120000 | Out-Null
            Add-Check 'service_created' $true "$serviceName -> $newImagePath"
        } else {
            Stop-Service -Name $serviceName -Force -ErrorAction Stop
            if ($builtInRequested -and (Get-CimInstance Win32_Service -Filter "Name='$serviceName'").StartName -notin @('LocalSystem', 'NT AUTHORITY\SYSTEM')) {
                & sc.exe config $serviceName obj= LocalSystem | Out-Null
                if ($LASTEXITCODE -ne 0) { throw "Cannot switch service '$serviceName' to LocalSystem" }
            }
            Set-ItemProperty -LiteralPath $reg -Name ImagePath -Value $newImagePath
        }
        $script:verifySinceUtc=[DateTime]::UtcNow
        Start-Service -Name $serviceName -ErrorAction Stop
        (Get-Service -Name $serviceName).WaitForStatus('Running', [TimeSpan]::FromSeconds(30))
        Add-Check 'service_running' $true "$serviceName -> $newImagePath"
        if (-not (Verify-DataPlane $topology $node)) { throw 'New release failed data-plane verification' }
        Save-MonitoringSwitchState $pendingState
    } catch {
        Add-Check 'service_switch' $false $_.Exception.Message
        if ($oldImagePath) {
            Stop-Service -Name $serviceName -Force -ErrorAction SilentlyContinue
            Set-ItemProperty -LiteralPath $reg -Name ImagePath -Value $oldImagePath
            Start-Service -Name $serviceName -ErrorAction Stop
            (Get-Service -Name $serviceName).WaitForStatus('Running', [TimeSpan]::FromSeconds(30))
            Add-Check 'automatic_rollback' $true 'Restored previous service image and configuration'
        } elseif (Get-Service -Name $serviceName -ErrorAction SilentlyContinue) {
            Stop-Service -Name $serviceName -Force -ErrorAction SilentlyContinue
        }
        throw
    }
}

try {
    if ($Action -in @('Install','Upgrade','Rollback')) {
        $deploymentLock=New-Object Threading.Mutex($false,'Global\SharePointMonitoring.RoleDeployment')
        try { $deploymentLockHeld=$deploymentLock.WaitOne(0) }
        catch [Threading.AbandonedMutexException] { $deploymentLockHeld=$true }
        if (-not $deploymentLockHeld) { throw 'Another role deployment is running on this host' }
    }
    Add-Check 'administrator' ([bool]((New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator))) '安装和回滚需要管理员权限'
    $dotnet = Get-Command dotnet.exe -ErrorAction SilentlyContinue
    $runtime10 = if ($dotnet) { @(& $dotnet.Source --list-runtimes | Where-Object { $_ -match '^Microsoft\.NETCore\.App 10\.' }).Count -gt 0 } else { $false }
    if ($Role -ne 'FarmInventory' -and $Action -ne 'Rollback') { Add-Check 'dotnet_runtime' $runtime10 'Requires Microsoft.NETCore.App 10.x' }
    $spoolFree = (Get-PSDrive -Name (Split-Path -Qualifier $env:ProgramData).TrimEnd(':')).Free
    if ($Action -ne 'Rollback') { Add-Check 'spool_disk_free' ($spoolFree -gt 5GB) ("ProgramData 剩余 {0:N1} GB" -f ($spoolFree / 1GB)) }

    $topology = Get-Topology
    $node = Get-Node $topology
    $centerBootstrapOnly = Test-CenterBootstrapOnly $topology
    Add-Check 'topology_node' $true "$($node.name) roles=$($node.roles -join ',')"
    if ($Action -notin @('Rollback', 'Verify')) {
    Add-Check 'sql_schema' (Test-SqlConnection $topology -AllowEmptySchema:$centerBootstrapOnly) "Monitoring DB $($topology.monitoringSql.server)/$($topology.monitoringSql.database)" `
        $(if ($Role -eq 'FarmInventory') { 'warning' } else { 'required' })
    }
    if ($Action -ne 'Rollback' -and -not ($Action -in @('Install','Preflight') -and $Role -eq 'Center') -and
        -not $centerBootstrapOnly) {
    try {
        $health = Invoke-RestMethod -Uri "$($topology.centerBaseUrl.TrimEnd('/'))/health" -TimeoutSec 15
        Add-Check 'center_tls_http' $true "GET $($topology.centerBaseUrl)/health -> 200"
    } catch {
        Add-Check 'center_tls_http' $false $_.Exception.Message
    }
    }

    if ($PackageDir) {
        Add-Check 'package_exists' (Test-Path -LiteralPath $PackageDir) $PackageDir
        $manifestPath = Join-Path $PackageDir 'manifest.json'
        if (Test-Path -LiteralPath $manifestPath) {
            $manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
            $bad = @()
            foreach ($f in @($manifest.files)) {
                $path = Resolve-MonitoringChildPath $PackageDir $f.path
                if (-not (Test-Path -LiteralPath $path)) { $bad += "$($f.path):missing"; continue }
                $actual = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()
                if ($actual -ne $f.sha256) { $bad += "$($f.path):sha256" }
            }
            Add-Check 'package_sha256' ($bad.Count -eq 0) $(if ($bad.Count) { $bad -join '; ' } else { "version=$($manifest.version) schema=$($manifest.schemaVersion)" })
        } else {
            Add-Check 'package_manifest' $false '缺少 manifest.json'
        }
    }

    $requiredFailed = @($checks | Where-Object { -not $_.pass -and $_.severity -eq 'required' })
    if ($Action -eq 'Preflight') {
        $status = if ($requiredFailed.Count) { 'FAIL' } else { 'PASS' }
        Write-Report $status
        $checks | Format-Table name, pass, severity, detail -AutoSize
        if ($requiredFailed.Count) { exit 1 }
        Write-Host "preflight-passed report=$ReportPath"
        exit 0
    }
    if ($requiredFailed.Count) { throw "预检失败：" + (($requiredFailed | ForEach-Object { "$($_.name)=$($_.detail)" }) -join '; ') }

    switch ($Action) {
        { $_ -in @('Install','Upgrade') } {
            if (-not $PackageDir) { throw 'PackageDir or ReleaseRoot is required' }
            switch ($Role) {
                'Center' { Invoke-CenterSwitch }
                'Worker' { Invoke-ServiceSwitch 'SharePointMonitoring.Worker' 'Monitoring.Worker.dll' }
                'WfeAgent' { Invoke-ServiceSwitch 'SharePointMonitoring.Agent' 'Monitoring.Agent.dll' }
                'SqlCollector' { Invoke-ServiceSwitch 'SharePointMonitoring.SqlCollector' 'Monitoring.SqlCollector.dll' }
                'FarmInventory' { Invoke-FarmSwitch }
            }
        }
        'Rollback' {
            Invoke-MonitoringRollback
        }
        'Verify' { }
    }

    $verified = if ($script:serviceVerified) { $true } else { Verify-DataPlane $topology $node }
    Add-Check 'real_data_plane' $verified "heartbeat + module + fresh target table via /api/health/installation"
    $status = if ($verified) { 'PASS' } else { 'FAIL' }
    Write-Report $status
    $checks | Format-Table name, pass, severity, detail -AutoSize
    if (-not $verified) { exit 1 }
    Write-Host "install-monitoring-role-done status=PASS report=$ReportPath"
} catch {
    Add-Check 'installer' $false $_.Exception.Message
    Write-Report 'FAIL'
    Write-Host "安装器失败：$($_.Exception.Message)"
    exit 1
} finally {
    if ($deploymentLockHeld) { $deploymentLock.ReleaseMutex() }
    if ($deploymentLock) { $deploymentLock.Dispose() }
}
