<#
.SYNOPSIS
Read-only probe for SharePoint 2019 platform-health object-model APIs.

.DESCRIPTION
Runs on a SharePoint farm server under the farm administrator identity.
It prints available cmdlets, relevant service instances, timer jobs and the
Health Analyzer rule types/properties. No platform object is modified.
#>
[CmdletBinding()]
param(
    [string]$LogPath = 'C:\SharePointMonitoring\tools\probe-sphealth-om.log'
)

$ErrorActionPreference = 'Continue'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}

Set-Content -LiteralPath $LogPath -Value ("# probe SharePoint health OM " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8

try {
    Add-PSSnapin Microsoft.SharePoint.PowerShell -ErrorAction Stop
    W 'PSSnapin loaded'
} catch {
    W ("PSSnapin load failed: " + $_.Exception.Message)
    exit 1
}

W '--- relevant cmdlets ---'
Get-Command -Module Microsoft.SharePoint.PowerShell -ErrorAction SilentlyContinue |
    Where-Object { $_.Name -match 'Health|Timer|Search|ServiceInstance' } |
    Sort-Object Name |
    ForEach-Object { W ("cmdlet " + $_.Name) }

W '--- service instances (filtered) ---'
try {
    Get-SPServiceInstance -ErrorAction Stop |
        Where-Object { $_.TypeName -match 'Search|Cache|Timer|Web|Foundation' } |
        Select-Object TypeName, Status, Server, Id |
        Format-Table -AutoSize |
        Out-String -Width 260 |
        ForEach-Object { W $_ }
} catch { W ("service instances failed: " + $_.Exception.Message) }

W '--- local search service instance ---'
try {
    Get-SPEnterpriseSearchServiceInstance -Local -ErrorAction Stop |
        Select-Object TypeName, Status, Server, Id |
        Format-List |
        Out-String -Width 260 |
        ForEach-Object { W $_ }
} catch { W ("search instance failed: " + $_.Exception.Message) }

W '--- timer job sample ---'
try {
    Get-SPTimerJob -ErrorAction Stop |
        Select-Object -First 8 Name, Status, IsDisabled, LastRunTime, Schedule, WebApplication |
        Format-Table -AutoSize |
        Out-String -Width 300 |
        ForEach-Object { W $_ }
} catch { W ("timer jobs failed: " + $_.Exception.Message) }

W '--- health analyzer cmdlet sample ---'
try {
    Get-SPHealthAnalysisRule -ErrorAction Stop |
        Select-Object -First 3 * |
        Format-List |
        Out-String -Width 300 |
        ForEach-Object { W $_ }
} catch { W ("health rules failed: " + $_.Exception.Message) }

W '--- health analyzer types ---'
try {
    [Microsoft.SharePoint.Administration.SPFarm].Assembly.GetTypes() |
        Where-Object { $_.Name -match 'HealthAnalysis|HealthRule|HealthReport' } |
        Sort-Object FullName |
        ForEach-Object { W ("type " + $_.FullName) }
} catch { W ("type scan failed: " + $_.Exception.Message) }

W '--- health analyzer rule instance properties ---'
try {
    $t = [Microsoft.SharePoint.Administration.SPHealthAnalysisRuleInstance]
    W ("type " + $t.FullName)
    $t.GetProperties([System.Reflection.BindingFlags]'Public,Instance,Static') |
        Sort-Object Name |
        ForEach-Object { W ("property " + $_.PropertyType.Name + " " + $_.Name) }
    $t.GetMethods([System.Reflection.BindingFlags]'Public,Instance,Static') |
        Where-Object { -not $_.IsSpecialName } |
        Sort-Object Name |
        ForEach-Object { W ("method " + $_.Name) }
} catch { W ("rule instance reflection failed: " + $_.Exception.Message) }

'probe-sphealth-om-done'
