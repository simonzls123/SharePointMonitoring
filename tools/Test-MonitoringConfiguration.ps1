[CmdletBinding()]
param([string]$OutputRoot)
$ErrorActionPreference='Stop'
if (-not $OutputRoot) { $OutputRoot=Join-Path (Split-Path -Parent $PSScriptRoot) 'out\configuration-contract-tests' }
. (Join-Path $PSScriptRoot 'MonitoringRelease.Common.ps1')
$root=Join-Path $OutputRoot ([guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $root -Force | Out-Null
$results=New-Object System.Collections.Generic.List[object]
function Case([string]$Name,[scriptblock]$Body) {
    try { & $Body; $results.Add(@{name=$Name;pass=$true}) }
    catch { $results.Add(@{name=$Name;pass=$false;error=$_.Exception.Message}) }
}
function Require([bool]$condition,[string]$reason) { if (-not $condition) { throw $reason } }
$top=@{centerBaseUrl='https://monitoring.example.invalid';monitoringSql=@{server='sql.example.invalid';database='Monitor';connectionStringEnv='SPM_CONFIG_TEST_UNUSED'};
    diagnostics=@{allowCapture=$false;operators=@('EXAMPLE\operator');operatorGroups=@()};
    modules=@{WfeAgent=@('PerfCounter','Uls');SqlCollector=@('Waits','FileIo','Diagnostics');FarmInventory=@('Inventory','PlatformHealth')};
    nodes=@(@{name='TEST-NODE';roles=@('Center','Worker','WfeAgent','SqlCollector','FarmInventory');agentId='TEST-AGENT';sqlAgentId='TEST-SQL';sqlServerId=7;farmAgentId='TEST-FARM';ulsLogDirectory='C:\TestLogs'})}
$topPath=Join-Path $root 'environment.json';Write-MonitoringPrivateJson $topPath $top
$builder=Join-Path $PSScriptRoot 'New-MonitoringConfiguration.ps1'
Case 'Agent preserves dedicated SQL identity and restricts capture by default' {
    $base=Join-Path $root 'agent-base.json';$output=Join-Path $root 'agent.json'
    Write-MonitoringPrivateJson $base @{Agent=@{Token='test-only-placeholder';SqlConnectionString='Server=example;Database=Monitor;Integrated Security=True';CustomSetting=123;Modules=@{Performance=@{Enabled=$true;AllowRemoteOverride=$false;IntervalSeconds=123}}}}
    & $builder -TopologyPath $topPath -NodeName TEST-NODE -Role WfeAgent -BaseConfigPath $base -OutputPath $output
    $c=Get-Content -LiteralPath $output -Raw | ConvertFrom-Json
    Require ($c.Agent.Token -eq 'test-only-placeholder') 'Agent upgrade replaced the live token'
    Require ($c.Agent.SqlConnectionString -eq 'Server=example;Database=Monitor;Integrated Security=True') 'Connection identity changed'
    Require (-not $c.Agent.ProcessActivity.AllowCapture -and -not $c.Agent.CaptureProcessDumpOnAnomaly) 'Unexpected profiling/dump enablement'
    Require ($c.Agent.Modules.ProcessMonitoring.Enabled -and $c.Agent.Modules.Performance.Enabled -and $c.Agent.CustomSetting -eq 123) 'Configuration lost'
    Require ($c.Agent.Modules.Performance.IntervalSeconds -eq 123 -and -not $c.Agent.Modules.Performance.AllowRemoteOverride) 'Module tuning/local lock changed'
    Require ((Get-Acl -LiteralPath $output).AreAccessRulesProtected) 'Secret file inherited broad access'
}
Case 'Agent upgrade preserves tighter diagnostic budgets and local module locks' {
    $base=Join-Path $root 'agent-budget-base.json';$output=Join-Path $root 'agent-budget.json'
    Write-MonitoringPrivateJson $base @{Agent=@{Token='test-only-placeholder';SqlConnectionString='Server=example;Database=Monitor;Integrated Security=True';
        ProcessActivity=@{AllowCapture=$true;SampleSeconds=10;CaptureSeconds=5;CooldownMinutes=60;MaximumAutomaticPerHour=1;MaximumCaptureSecondsPerHour=10;CpuThresholdPercent=45;CpuSustainSeconds=90;MemoryGrowthWindowSeconds=300;MemoryGrowthMiB=512;MemoryGrowthRatio=0.2};
        Modules=@{ProcessMonitoring=@{Enabled=$false;AllowRemoteOverride=$false;IntervalSeconds=10};ProcessActivity=@{Enabled=$true;AllowRemoteOverride=$false}}}}
    & $builder -TopologyPath $topPath -NodeName TEST-NODE -Role WfeAgent -BaseConfigPath $base -OutputPath $output
    $c=Get-Content -LiteralPath $output -Raw | ConvertFrom-Json
    Require ($c.Agent.Token -eq 'test-only-placeholder') 'Agent budget upgrade replaced the live token'
    Require (-not $c.Agent.ProcessActivity.AllowCapture) 'Environment capture guard was not applied'
    Require ($c.Agent.ProcessActivity.SampleSeconds -eq 10 -and $c.Agent.ProcessActivity.CaptureSeconds -eq 5 -and $c.Agent.ProcessActivity.CooldownMinutes -eq 60 -and $c.Agent.ProcessActivity.MaximumAutomaticPerHour -eq 1 -and $c.Agent.ProcessActivity.MaximumCaptureSecondsPerHour -eq 10) 'Upgrade increased diagnostic resource budget'
    Require ($c.Agent.ProcessActivity.CpuThresholdPercent -eq 45 -and $c.Agent.ProcessActivity.CpuSustainSeconds -eq 90 -and $c.Agent.ProcessActivity.MemoryGrowthWindowSeconds -eq 300 -and $c.Agent.ProcessActivity.MemoryGrowthMiB -eq 512 -and $c.Agent.ProcessActivity.MemoryGrowthRatio -eq 0.2) 'Pressure thresholds reset'
    Require (-not $c.Agent.Modules.ProcessMonitoring.AllowRemoteOverride -and -not $c.Agent.Modules.ProcessActivity.AllowRemoteOverride -and $c.Agent.Modules.ProcessMonitoring.IntervalSeconds -eq 10) 'Local module locks or tuning reset'
}
Case 'Agent SQL security flags are derived from the explicit connection string' {
    $sqlLogin=Join-Path $root 'agent-sql-login-base.json';$sqlLoginOut=Join-Path $root 'agent-sql-login.json'
    Write-MonitoringPrivateJson $sqlLogin @{Agent=@{Token='test-only-placeholder';SqlConnectionString='Server=example;Database=Monitor;User ID=test_user;Password=test_password;Encrypt=True;TrustServerCertificate=True'}}
    & $builder -TopologyPath $topPath -NodeName TEST-NODE -Role WfeAgent -BaseConfigPath $sqlLogin -OutputPath $sqlLoginOut
    $sqlLoginConfig=Get-Content -LiteralPath $sqlLoginOut -Raw|ConvertFrom-Json
    Require (-not $sqlLoginConfig.Agent.RequireIntegratedSqlSecurity -and $sqlLoginConfig.Agent.RequireSecureSqlTransport) 'Explicit SQL login test flags were not generated'

    $integrated=Join-Path $root 'agent-integrated-base.json';$integratedOut=Join-Path $root 'agent-integrated.json'
    Write-MonitoringPrivateJson $integrated @{Agent=@{Token='test-only-placeholder';SqlConnectionString='Server=example;Database=Monitor;Integrated Security=True;Encrypt=True;TrustServerCertificate=False'}}
    & $builder -TopologyPath $topPath -NodeName TEST-NODE -Role WfeAgent -BaseConfigPath $integrated -OutputPath $integratedOut
    $integratedConfig=Get-Content -LiteralPath $integratedOut -Raw|ConvertFrom-Json
    Require ($integratedConfig.Agent.RequireIntegratedSqlSecurity -and $integratedConfig.Agent.RequireSecureSqlTransport) 'Integrated secure SQL flags were not generated'
}
Case 'SQL collector uses ControlToken and keeps target and ingestion identities separate' {
    $base=Join-Path $root 'sql-base.json';$output=Join-Path $root 'sql.json'
    Write-MonitoringPrivateJson $base @{SqlCollector=@{ControlToken='test-control-token';ConnectionString='Server=target;Integrated Security=True';MonitoringConnectionString='Server=monitor;Integrated Security=True'}}
    & $builder -TopologyPath $topPath -NodeName TEST-NODE -Role SqlCollector -BaseConfigPath $base -OutputPath $output
    $c=Get-Content -LiteralPath $output -Raw | ConvertFrom-Json
    Require ($c.SqlCollector.ControlToken -eq 'test-control-token' -and -not $c.SqlCollector.Token) 'Wrong token option'
    Require ($c.SqlCollector.ConnectionString -ne $c.SqlCollector.MonitoringConnectionString) 'Read and write identities collapsed'
    Require ($c.SqlCollector.Modules.WaitStats.Enabled -and $c.SqlCollector.Modules.FileIo.Enabled -and $c.SqlCollector.Modules.TopSql.Enabled) 'Incorrect module aliases'
}
Case 'Farm generation retains existing source choices during upgrade' {
    $base=Join-Path $root 'farm-base.json';$output=Join-Path $root 'farm.json'
    Write-MonitoringPrivateJson $base @{Token='test-control-token';EnableIisSource=$true;EnableAuditSource=$true;SiteUrls=@('https://sharepoint.example.invalid')}
    & $builder -TopologyPath $topPath -NodeName TEST-NODE -Role FarmInventory -BaseConfigPath $base -OutputPath $output
    $c=Get-Content -LiteralPath $output -Raw | ConvertFrom-Json
    Require ($c.Token -eq 'test-control-token') 'Farm upgrade replaced the live token'
    Require ($c.EnableIisSource -and $c.EnableAuditSource -and $c.EnablePlatformHealthSource -and $c.SiteUrls.Count -eq 1) 'Existing sources lost'
}
Case 'Missing fresh-install secret fails without output' {
    $output=Join-Path $root 'invalid.json';$rejected=$false
    try { & $builder -TopologyPath $topPath -NodeName TEST-NODE -Role WfeAgent -OutputPath $output } catch { $rejected=$true }
    Require ($rejected -and -not (Test-Path -LiteralPath $output)) 'Invalid installation accepted'
}
Case 'Fresh configurations read all secrets directly from the JSON file' {
    $directTop=ConvertTo-MonitoringMap ($top | ConvertTo-Json -Depth 12 | ConvertFrom-Json)
    $directTop.nodes[0].monitoredSql=@{server='target';database='master';integratedSecurity=$true;trustServerCertificate=$true}
    $directTop.nodes[0].siteUrls=@('https://sharepoint.example.invalid')
    $directEnvironment=Join-Path $root 'direct-secret-environment.json'
    Write-MonitoringPrivateJson $directEnvironment $directTop
    $secretPath=Join-Path $root 'deployment-secrets.json'
    Write-MonitoringPrivateJson $secretPath @{
        SPM_CONFIG_TEST_UNUSED='Server=monitor;Database=Monitor;User ID=test_user;Password=test_password;Encrypt=True;TrustServerCertificate=True'
        agents=@{ 'TEST-AGENT'=@{ token='file-agent-token' } }
        collectors=@{ 'TEST-SQL'=@{ token='file-sql-token' } }
        farms=@{ 'TEST-FARM'=@{ token='file-farm-token' } }
    }
    foreach($role in @('WfeAgent','SqlCollector','FarmInventory')) {
        $output=Join-Path $root ("file-secret-{0}.json" -f $role)
        & $builder -TopologyPath $directEnvironment -NodeName TEST-NODE -Role $role `
            -SecretsPath $secretPath -OutputPath $output
        $config=Get-Content -LiteralPath $output -Raw | ConvertFrom-Json
        $token=switch($role) {
            'WfeAgent' { $config.Agent.Token }
            'SqlCollector' { $config.SqlCollector.ControlToken }
            'FarmInventory' { $config.Token }
        }
        Require ($token -like 'file-*-token') 'Role token was not loaded from the local secret file'
        if($role -eq 'SqlCollector') {
            Require (-not $config.SqlCollector.RequireIntegratedWriteSecurity -and
                $config.SqlCollector.RequireSecureWriteTransport) 'SQL-auth writer security flags were not derived from the connection'
        }
    }
}
Case 'Center upgrade keeps the deliberate manual migration policy' {
    $base=Join-Path $root 'center-base.json';$output=Join-Path $root 'center.json'
    Write-MonitoringPrivateJson $base @{Monitoring=@{ConnectionString='Server=monitor;Database=Monitor;Integrated Security=True';AutoMigrate=$false}}
    & $builder -TopologyPath $topPath -NodeName TEST-NODE -Role Center -BaseConfigPath $base -OutputPath $output
    $c=Get-Content -LiteralPath $output -Raw | ConvertFrom-Json
    Require (-not $c.Monitoring.AutoMigrate) 'Upgrade silently enabled historical migration replay'
}
Case 'APP node can override shared WFE modules without IIS or ULS paths' {
    $appTop=ConvertTo-MonitoringMap ($top | ConvertTo-Json -Depth 12 | ConvertFrom-Json)
    $appTop.nodes[0].serverRole='APP'
    $appTop.nodes[0].Remove('ulsLogDirectory')
    $appTop.nodes[0].modules=@{WfeAgent=@('ProcessMonitoring','WindowsServices')}
    $environment=Join-Path $root 'app-environment.json';Write-MonitoringPrivateJson $environment $appTop
    $base=Join-Path $root 'app-base.json';$output=Join-Path $root 'app.json'
    Write-MonitoringPrivateJson $base @{Agent=@{Token='test-only-placeholder';SqlConnectionString='Server=example;Database=Monitor;Integrated Security=True';Modules=@{UlsErrors=@{Enabled=$true;AllowRemoteOverride=$false};IisTraffic=@{Enabled=$true};IisAppPools=@{Enabled=$true}}}}
    & $builder -TopologyPath $environment -NodeName TEST-NODE -Role WfeAgent -BaseConfigPath $base -OutputPath $output
    $c=Get-Content -LiteralPath $output -Raw | ConvertFrom-Json
    Require ($c.Agent.ServerRole -eq 'APP' -and $c.Agent.Modules.ProcessMonitoring.Enabled -and $c.Agent.Modules.WindowsServices.Enabled) 'APP module selection lost'
    Require (-not $c.Agent.Modules.UlsErrors.Enabled -and -not $c.Agent.Modules.IisTraffic.Enabled -and -not $c.Agent.Modules.IisAppPools.Enabled) 'Unrelated log modules remain enabled'
    Require (-not $c.Agent.UlsLogDirectory -and -not $c.Agent.IisLogDirectory) 'APP deployment required or invented log paths'
    Require (-not $c.Agent.Modules.UlsErrors.AllowRemoteOverride) 'Existing log module local lock was lost'
}
Case 'Enabled ULS uses the standard SharePoint 2019 path when omitted' {
    $badTop=ConvertTo-MonitoringMap ($top | ConvertTo-Json -Depth 12 | ConvertFrom-Json)
    $badTop.nodes[0].Remove('ulsLogDirectory')
    $environment=Join-Path $root 'missing-uls-environment.json';Write-MonitoringPrivateJson $environment $badTop
    $base=Join-Path $root 'missing-uls-base.json';$output=Join-Path $root 'missing-uls.json'
    Write-MonitoringPrivateJson $base @{Agent=@{Token='test-only-placeholder';SqlConnectionString='Server=example;Database=Monitor;Integrated Security=True'}}
    & $builder -TopologyPath $environment -NodeName TEST-NODE -Role WfeAgent -BaseConfigPath $base -OutputPath $output
    $config=Get-Content -LiteralPath $output -Raw | ConvertFrom-Json
    Require ($config.Agent.UlsLogDirectory -eq 'C:\Program Files\Common Files\Microsoft Shared\Web Server Extensions\16\LOGS') 'Standard ULS path was not applied'
}
Case 'One JSON SQL account is used for every role without per-agent credentials' {
    $oneTop=ConvertTo-MonitoringMap ($top | ConvertTo-Json -Depth 12 | ConvertFrom-Json)
    $oneTop.monitoringSql=@{
        server='sql.example.invalid'
        database='Monitor'
        username='shared_sql_user'
        password='shared_sql_password'
        trustServerCertificate=$true
    }
    $oneTop.nodes[0].agentToken='direct-agent-token'
    $oneTop.nodes[0].sqlToken='direct-sql-token'
    $oneTop.nodes[0].farmToken='direct-farm-token'
    $oneTop.nodes[0].monitoredSql=@{
        server='sql.example.invalid'
        database='master'
        username='shared_sql_user'
        password='shared_sql_password'
        trustServerCertificate=$true
    }
    $oneTop.nodes[0].siteUrls=@('https://sharepoint.example.invalid')
    $oneEnvironment=Join-Path $root 'one-account-environment.json'
    Write-MonitoringPrivateJson $oneEnvironment $oneTop

    foreach($role in @('Center','WfeAgent','SqlCollector')) {
        $output=Join-Path $root ("one-account-{0}.json" -f $role)
        & $builder -TopologyPath $oneEnvironment -NodeName TEST-NODE -Role $role -OutputPath $output
        $config=Get-Content -LiteralPath $output -Raw | ConvertFrom-Json
        $connection=switch($role) {
            'Center' { $config.Monitoring.ConnectionString }
            'WfeAgent' { $config.Agent.SqlConnectionString }
            'SqlCollector' { $config.SqlCollector.MonitoringConnectionString }
        }
        $connectionBuilder=New-Object System.Data.SqlClient.SqlConnectionStringBuilder($connection)
        Require ($connectionBuilder['User ID'] -eq 'shared_sql_user') "$role did not use the shared SQL user"
        Require ($connectionBuilder['Password'] -eq 'shared_sql_password') "$role did not use the JSON SQL password"
        Require (-not $connectionBuilder['Integrated Security']) "$role unexpectedly used integrated SQL authentication"
    }
    $legacyBase=Join-Path $root 'one-account-legacy-base.json'
    Write-MonitoringPrivateJson $legacyBase @{
        Agent=@{SqlConnectionString='Server=sql.example.invalid;Database=Monitor;User ID=old_agent_login;Password=old_password;Encrypt=True;TrustServerCertificate=True'}
        SqlCollector=@{
            ConnectionString='Server=sql.example.invalid;Database=master;User ID=old_source_login;Password=old_password;Encrypt=True;TrustServerCertificate=True'
            MonitoringConnectionString='Server=sql.example.invalid;Database=Monitor;User ID=old_collector_login;Password=old_password;Encrypt=True;TrustServerCertificate=True'
        }
    }
    foreach($role in @('WfeAgent','SqlCollector')) {
        $output=Join-Path $root ("one-account-override-{0}.json" -f $role)
        & $builder -TopologyPath $oneEnvironment -NodeName TEST-NODE -Role $role `
            -BaseConfigPath $legacyBase -OutputPath $output
        $config=Get-Content -LiteralPath $output -Raw | ConvertFrom-Json
        $connection=if($role -eq 'WfeAgent') { $config.Agent.SqlConnectionString } else { $config.SqlCollector.MonitoringConnectionString }
        $connectionBuilder=New-Object System.Data.SqlClient.SqlConnectionStringBuilder($connection)
        Require ($connectionBuilder['User ID'] -eq 'shared_sql_user') "$role kept the legacy SQL identity during one-account override"
    }
}
Case 'Simplified input carries the SQL account and built-in runtime identities' {
    $inputPath=Join-Path $root 'one-account-input.json'
    $environmentPath=Join-Path $root 'one-account-generated.json'
    $input=@{
        environmentName='OneAccount'
        environmentId=7
        centerBaseUrl='http://monitor.example.invalid:5000'
        monitoringSql=@{server='sql.example.invalid';database='Monitor';username='shared_sql_user';password='shared_sql_password';trustServerCertificate=$true}
        serviceAccount=@{username='LocalSystem'}
        centerIis=@{siteName='SharePointMonitoring';poolName='MonitoringCenterPool';protocol='http';port=5000;hostHeader='monitor.example.invalid';certificateThumbprint='';appPoolAccount=''}
        nodes=@(
            @{name='TEST-NODE';address='test-node.example.invalid';roles=@('Center','Worker','WfeAgent');serverRole='WFE'},
            @{name='SQL-NODE';address='sql-node.example.invalid';roles=@('SqlCollector');sqlAgentId='TEST-SQL';monitoredSqlServer='sql.example.invalid';monitoredSqlDatabase='master';monitoredSqlTrustServerCertificate=$true}
        )
    }
    $input | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $inputPath -Encoding UTF8
    & (Join-Path $PSScriptRoot 'New-MonitoringEnvironment.ps1') -InputPath $inputPath -OutputPath $environmentPath
    $generated=Get-Content -LiteralPath $environmentPath -Raw | ConvertFrom-Json
    Require ($generated.monitoringSql.username -eq 'shared_sql_user' -and $generated.monitoringSql.password -eq 'shared_sql_password') 'SQL credentials were not carried into environment.json'
    Require ($generated.serviceAccount.username -eq 'LocalSystem') 'Built-in service identity was not preserved'
    Require ([string]::IsNullOrEmpty([string]$generated.centerIis.appPoolAccount)) 'ApplicationPoolIdentity was not selected'
    Require ($generated.centerIis.enableWindowsAuthentication -eq $false) 'Windows authentication was not disabled'
    $collector=$generated.nodes | Where-Object { @($_.roles) -contains 'SqlCollector' }
    Require ($collector.monitoredSql.username -eq 'shared_sql_user' -and $collector.monitoredSql.password -eq 'shared_sql_password') 'SQL collector did not inherit the shared account'
}
Case 'Optional Windows service account password stays in environment JSON' {
    $inputPath=Join-Path $root 'service-account-input.json'
    $environmentPath=Join-Path $root 'service-account-environment.json'
    $input=@{
        environmentName='ServiceAccountJson'
        environmentId=8
        centerBaseUrl='http://monitor.example.invalid:5000'
        monitoringSql=@{server='sql.example.invalid';database='Monitor';username='shared_sql_user';password='shared_sql_password';trustServerCertificate=$true}
        serviceAccount=@{username='EXAMPLE\svc-spm';password='service_password_from_json'}
        centerIis=@{siteName='SharePointMonitoring';poolName='MonitoringCenterPool';protocol='http';port=5000;hostHeader='monitor.example.invalid';certificateThumbprint='';appPoolAccount=''}
        nodes=@(@{name='TEST-NODE';address='test-node.example.invalid';roles=@('Center','Worker')})
    }
    $input | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $inputPath -Encoding UTF8
    & (Join-Path $PSScriptRoot 'New-MonitoringEnvironment.ps1') -InputPath $inputPath -OutputPath $environmentPath
    $generated=Get-Content -LiteralPath $environmentPath -Raw | ConvertFrom-Json
    Require ($generated.serviceAccount.username -eq 'EXAMPLE\svc-spm' -and
        $generated.serviceAccount.password -eq 'service_password_from_json') 'Windows service credentials were not kept in JSON'
}
Case 'Wrong node is rejected' {
    $rejected=$false
    try { & $builder -TopologyPath $topPath -NodeName WRONG -Role Center -OutputPath (Join-Path $root 'wrong.json') } catch { $rejected=$true }
    Require $rejected 'Wrong node accepted'
}
$results | ForEach-Object { [pscustomobject]$_ } | Format-Table -AutoSize
$results | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $OutputRoot 'latest.json') -Encoding UTF8
if (@($results | Where-Object { -not $_.pass }).Count) { throw 'Configuration contract tests failed' }
exit 0
