<#
.SYNOPSIS
Third read-only probe for Health Reports fields and Timer Job history.
#>
[CmdletBinding()]
param(
    [string]$LogPath = 'C:\SharePointMonitoring\tools\probe-sphealth-om3.log'
)

$ErrorActionPreference = 'Continue'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}

Set-Content -LiteralPath $LogPath -Value ("# probe SharePoint health OM 3 " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8
try { Add-PSSnapin Microsoft.SharePoint.PowerShell -ErrorAction Stop; W 'PSSnapin loaded' }
catch { W ("PSSnapin load failed: " + $_.Exception.Message); exit 1 }

$healthList = $null
try {
    $apps = Get-SPWebApplication -IncludeCentralAdministration -ErrorAction Stop
    foreach ($app in @($apps)) {
        if (-not $app.IsAdministrationWebApplication) { continue }
        foreach ($site in $app.Sites) {
            foreach ($list in $site.RootWeb.Lists) {
                if ($list.GetType().FullName -eq 'Microsoft.SharePoint.Administration.Health.SPHealthReportsList') {
                    $healthList = $list
                    break
                }
            }
            if ($healthList) { break }
        }
        if ($healthList) { break }
    }
} catch { W ("health list discovery failed: " + $_.Exception.Message) }

if (-not $healthList) {
    W 'health reports list not found'
    'probe-sphealth-om3-done'
    exit 0
}

W ("health reports list=" + $healthList.Title + " items=" + $healthList.ItemCount)
W '--- all report fields ---'
foreach ($field in @($healthList.Fields)) {
    W ("field internal=" + $field.InternalName + " title=" + $field.Title + " type=" + $field.Type + " hidden=" + $field.Hidden)
}

W '--- report items (first 5, all fields) ---'
$i = 0
foreach ($item in @($healthList.Items)) {
    $i++
    if ($i -gt 5) { break }
    W ("item id=" + $item.ID)
    foreach ($field in @($healthList.Fields)) {
        try {
            $value = $item[$field.InternalName]
            if ($null -eq $value) { continue }
            $text = [string]$value
            if ($text.Length -gt 260) { $text = $text.Substring(0, 260) }
            W ("  " + $field.InternalName + "=" + $text)
        } catch { }
    }
}

W '--- timer job history entry reflection ---'
try {
    $farm = [Microsoft.SharePoint.Administration.SPFarm]::Local
    $entries = @($farm.TimerService.JobHistoryEntries | Select-Object -First 20)
    W ("history entries sampled=" + $entries.Count)
    if ($entries.Count -gt 0) {
        $t = $entries[0].GetType()
        W ("entry type=" + $t.FullName)
        $t.GetProperties([System.Reflection.BindingFlags]'Public,Instance') |
            Sort-Object Name | ForEach-Object { W ("property " + $_.PropertyType.Name + " " + $_.Name) }
        foreach ($e in $entries) {
            W ("entry " + [string]$e)
            foreach ($p in @($t.GetProperties([System.Reflection.BindingFlags]'Public,Instance'))) {
                try {
                    $v = $p.GetValue($e, $null)
                    if ($null -ne $v) { W ("  " + $p.Name + "=" + [string]$v) }
                } catch { }
            }
        }
    }
} catch { W ("timer history failed: " + $_.Exception.Message) }

'probe-sphealth-om3-done'
