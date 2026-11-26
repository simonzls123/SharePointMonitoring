<#
.SYNOPSIS
Read-only discovery of SharePoint service applications, Search crawl state and Office Online components.
#>
[CmdletBinding()]
param([string]$LogPath = 'C:\SharePointMonitoring\tools\probe-sp-serviceapps.log')
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# probe service applications " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8
try { Add-PSSnapin Microsoft.SharePoint.PowerShell -ErrorAction Stop } catch { W ("snapin failed: " + $_.Exception.Message); exit 1 }
try {
    $apps = @(Get-SPServiceApplication -ErrorAction Stop)
    W ("service application count=" + $apps.Count)
    foreach ($app in $apps) {
        $props = $app.GetType().GetProperties([Reflection.BindingFlags]'Public,Instance') |
            Where-Object { $_.Name -match 'Status|Crawl|Error|Duration|Name|Type' }
        W ("APP " + $app.GetType().FullName + " | " + $app.DisplayName + " | " + $app.Status)
        foreach ($p in $props) {
            try {
                $v = $p.GetValue($app, $null)
                if ($null -ne $v) { W ("  " + $p.Name + "=" + [string]$v) }
            } catch { }
        }
    }
} catch { W ("Get-SPServiceApplication failed: " + $_.Exception.Message) }
try {
    $farm = [Microsoft.SharePoint.Administration.SPFarm]::Local
    W "--- farm service reflection ---"
    foreach ($service in @($farm.Services)) {
        W ("SERVICE " + $service.GetType().FullName + " | " + $service.Name)
        $service.GetType().GetProperties([Reflection.BindingFlags]'Public,Instance') |
            Where-Object { $_.Name -match 'Application|Service' } |
            ForEach-Object { W ("  property " + $_.PropertyType.FullName + " " + $_.Name) }
    }
} catch { W ("farm service reflection failed: " + $_.Exception.Message) }
try {
    W "--- search crawl ---"
    Get-SPEnterpriseSearchServiceApplication -ErrorAction Stop | ForEach-Object {
        $searchApp = $_
        W ("search app=" + $searchApp.Name)
        $searchApp.GetType().GetProperties([Reflection.BindingFlags]'Public,Instance') |
            Where-Object { $_.Name -match 'Crawl|Status|Error|Query|Duration' } |
            ForEach-Object {
                try { $v = $_.GetValue($searchApp, $null) } catch { $v = $null }
                if ($null -ne $v) { W ("  " + $_.Name + "=" + [string]$v) }
            }
    }
} catch { W ("search probe failed: " + $_.Exception.Message) }
W 'probe-sp-serviceapps-done'
