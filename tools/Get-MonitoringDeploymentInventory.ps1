<#
.SYNOPSIS
Read-only inventory of the exact nodes in a topology; credentials/configuration secrets are never reported.
.EXAMPLE
.\Get-MonitoringDeploymentInventory.ps1 -TopologyPath .\environment.json -Credential (Get-Credential) -OutputPath .\inventory.json
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$TopologyPath,
    [Parameter(Mandatory)][pscredential]$Credential,
    [Parameter(Mandatory)][string]$OutputPath
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'MonitoringRelease.Common.ps1')
$topology = Get-Content -LiteralPath $TopologyPath -Raw | ConvertFrom-Json
$inventory = New-Object System.Collections.Generic.List[object]
foreach ($node in $topology.nodes) {
    $session = $null
    $identityVerified = $false
    $driveName = 'SpmInventory' + ([guid]::NewGuid().ToString('N').Substring(0,8))
    try {
        $session = New-CimSession -ComputerName $node.name -Credential $Credential `
            -SessionOption (New-CimSessionOption -Protocol Dcom) -OperationTimeoutSec 15 -ErrorAction Stop
        $machine = Get-CimInstance -CimSession $session Win32_ComputerSystem -ErrorAction Stop
        if ($machine.Name -ine $node.name) { throw 'Remote machine identity does not match topology' }
        $identityVerified = $true
        $os = Get-CimInstance -CimSession $session Win32_OperatingSystem
        $services = @(Get-CimInstance -CimSession $session Win32_Service -Filter "Name LIKE 'SharePointMonitoring%'")
        $addresses = @(Get-CimInstance -CimSession $session Win32_NetworkAdapterConfiguration -Filter 'IPEnabled=True' |
            ForEach-Object { $_.IPAddress } | Where-Object { $_ -match '^\d+\.\d+\.\d+\.\d+$' })
        $share = "\\{0}\c$" -f $node.name
        # Reuse an existing authenticated SMB session; never disconnect the user's shares to change credentials.
        if (Test-Path -LiteralPath (Join-Path $share 'Windows')) {
            New-PSDrive -Name $driveName -PSProvider FileSystem -Root $share | Out-Null
        } else {
            New-PSDrive -Name $driveName -PSProvider FileSystem -Root $share -Credential $Credential | Out-Null
        }
        $driveRoot = $driveName + ':\'
        $runtimeRoot = Join-Path $driveRoot 'Program Files\dotnet\shared\Microsoft.NETCore.App'
        $runtimes = if (Test-Path -LiteralPath $runtimeRoot) { @(Get-ChildItem -LiteralPath $runtimeRoot -Directory | Select-Object -ExpandProperty Name) } else { @() }
        $serviceRows = @($services | ForEach-Object {
            $directory = try { Get-MonitoringServiceConfigurationDirectory $_.PathName } catch { $null }
            [pscustomobject]@{ name=$_.Name; state=$_.State; processId=$_.ProcessId; startMode=$_.StartMode;
                serviceAccount=$_.StartName; installDirectory=$directory }
        })
        $tasks = @(Get-CimInstance -CimSession $session -Namespace 'Root/Microsoft/Windows/TaskScheduler' `
            -ClassName MSFT_ScheduledTask -ErrorAction SilentlyContinue |
            Where-Object { $_.TaskName -eq 'AccessCollector' } |
            Select-Object TaskName,State)
        $sites = @()
        $iisConfig = Join-Path $driveRoot 'Windows\System32\inetsrv\config\applicationHost.config'
        if (Test-Path -LiteralPath $iisConfig) {
            [xml]$iis = Get-Content -LiteralPath $iisConfig -Raw
            $sites = @($iis.configuration.'system.applicationHost'.sites.site |
                Where-Object { $_.name -match 'Monitoring|SharePoint' } | ForEach-Object {
                    [pscustomobject]@{ name=$_.name; id=$_.id;
                        bindings=@($_.bindings.binding | ForEach-Object { $_.protocol + ' ' + $_.bindingInformation });
                        roots=@($_.application | Where-Object path -eq '/' |
                            ForEach-Object { $_.virtualDirectory } | Where-Object path -eq '/' |
                            ForEach-Object { $_.physicalPath }) }
                })
        }
        $inventory.Add([pscustomobject]@{
            node=$node.name; declaredAddress=$node.address; actualIpv4=$addresses;
            identityVerified=$true; inventoryComplete=$true; collectedUtc=[DateTime]::UtcNow.ToString('o');
            os=$os.Caption; lastBootUtc=$os.LastBootUpTime.ToUniversalTime().ToString('o');
            logicalProcessors=$machine.NumberOfLogicalProcessors;
            physicalMemoryGiB=[Math]::Round($machine.TotalPhysicalMemory/1GB,2);
            freeMemoryGiB=[Math]::Round($os.FreePhysicalMemory/1MB,2);
            declaredRoles=@($node.roles); dotnetRuntimes=$runtimes; services=$serviceRows;
            farmTasks=$tasks; iisSites=$sites
        })
    } catch {
        $inventory.Add([pscustomobject]@{ node=$node.name; identityVerified=$identityVerified;
            inventoryComplete=$false; error=$_.Exception.Message })
    } finally {
        if ($session) { Remove-CimSession $session }
        Remove-PSDrive -Name $driveName -ErrorAction SilentlyContinue
    }
}
$directory = Split-Path -Parent ([IO.Path]::GetFullPath($OutputPath))
New-Item -ItemType Directory -Path $directory -Force | Out-Null
$inventory.ToArray() | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $OutputPath -Encoding UTF8
$inventory.ToArray()
if (@($inventory | Where-Object { -not $_.inventoryComplete }).Count -gt 0) {
    throw "Some nodes could not be verified; see $OutputPath"
}
