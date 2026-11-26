<#
.SYNOPSIS
Second read-only probe for Health Analyzer reports, timer history and Central Administration lists.
#>
[CmdletBinding()]
param(
    [string]$LogPath = 'C:\SharePointMonitoring\tools\probe-sphealth-om2.log'
)

$ErrorActionPreference = 'Continue'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}

Set-Content -LiteralPath $LogPath -Value ("# probe SharePoint health OM 2 " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8
try { Add-PSSnapin Microsoft.SharePoint.PowerShell -ErrorAction Stop; W 'PSSnapin loaded' }
catch { W ("PSSnapin load failed: " + $_.Exception.Message); exit 1 }

W '--- correct Health Analysis Rule Instance ---'
try {
    $t = [Microsoft.SharePoint.Administration.Health.SPHealthAnalysisRuleInstance]
    W ("type " + $t.FullName)
    $t.GetProperties([System.Reflection.BindingFlags]'Public,Instance,Static') |
        Sort-Object Name | ForEach-Object { W ("property " + $_.PropertyType.FullName + " " + $_.Name) }
    $t.GetMethods([System.Reflection.BindingFlags]'Public,Instance,Static') |
        Where-Object { -not $_.IsSpecialName } |
        Sort-Object Name | ForEach-Object { W ("method " + $_.Name) }
} catch { W ("rule instance reflection failed: " + $_.Exception.Message) }

W '--- Health Reports List type ---'
foreach ($name in @('Microsoft.SharePoint.Administration.Health.SPHealthReportsList',
                    'Microsoft.SharePoint.Administration.Health.SPHealthRulesList')) {
    try {
        $t = [Type]::GetType($name + ', Microsoft.SharePoint')
        if ($null -eq $t) { W ("type not resolved " + $name); continue }
        W ("type " + $t.FullName + " base=" + $t.BaseType.FullName)
        $t.GetProperties([System.Reflection.BindingFlags]'Public,Instance,Static') |
            Sort-Object Name | ForEach-Object { W ("property " + $_.PropertyType.Name + " " + $_.Name) }
        $t.GetMethods([System.Reflection.BindingFlags]'Public,Instance,Static') |
            Where-Object { -not $_.IsSpecialName } |
            Sort-Object Name | ForEach-Object { W ("method " + $_.Name) }
    } catch { W ("type reflection failed " + $name + ": " + $_.Exception.Message) }
}

W '--- non-online timer jobs ---'
try {
    Get-SPTimerJob -ErrorAction Stop |
        Where-Object { $_.Status -ne 'Online' -or $_.IsDisabled } |
        Select-Object Name, Status, IsDisabled, LastRunTime, Schedule |
        Format-Table -AutoSize | Out-String -Width 300 | ForEach-Object { W $_ }
} catch { W ("timer filter failed: " + $_.Exception.Message) }

W '--- SPTimerJob properties/methods ---'
try {
    $t = [Microsoft.SharePoint.Administration.SPTimerJob]
    $t.GetProperties([System.Reflection.BindingFlags]'Public,Instance') |
        Sort-Object Name | ForEach-Object { W ("property " + $_.PropertyType.Name + " " + $_.Name) }
    $t.GetMethods([System.Reflection.BindingFlags]'Public,Instance') |
        Where-Object { -not $_.IsSpecialName } |
        Sort-Object Name | ForEach-Object { W ("method " + $_.Name) }
} catch { W ("timer reflection failed: " + $_.Exception.Message) }

W '--- timer service properties ---'
try {
    $farm = [Microsoft.SharePoint.Administration.SPFarm]::Local
    $ts = $farm.TimerService
    W ("timer service type " + $ts.GetType().FullName)
    $ts.GetType().GetProperties([System.Reflection.BindingFlags]'Public,Instance') |
        Sort-Object Name | ForEach-Object { W ("property " + $_.PropertyType.Name + " " + $_.Name) }
} catch { W ("timer service reflection failed: " + $_.Exception.Message) }

W '--- central admin health lists ---'
try {
    $apps = Get-SPWebApplication -IncludeCentralAdministration -ErrorAction Stop
    foreach ($app in @($apps)) {
        if (-not $app.IsAdministrationWebApplication) { continue }
        W ("central admin app " + $app.Name)
        foreach ($site in $app.Sites) {
            try {
                foreach ($list in $site.RootWeb.Lists) {
                    $typeName = $list.GetType().FullName
                    if ($list.Title -match 'Health|健康|状况' -or $typeName -match 'Health') {
                        W ("list " + $list.Title + " | " + $typeName + " | items=" + $list.ItemCount)
                        foreach ($field in @($list.Fields | Select-Object -First 12)) {
                            W ("  field " + $field.InternalName + " | " + $field.Title + " | " + $field.Type)
                        }
                        foreach ($item in @($list.Items | Select-Object -First 3)) {
                            W ("  item id=" + $item.ID + " title=" + $item.Title)
                        }
                    }
                }
            } catch { W ("central admin site failed: " + $_.Exception.Message) }
        }
    }
} catch { W ("central admin scan failed: " + $_.Exception.Message) }

'probe-sphealth-om2-done'
