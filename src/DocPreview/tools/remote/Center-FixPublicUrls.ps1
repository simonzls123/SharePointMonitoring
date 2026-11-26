<#
.SYNOPSIS
修归档中心的"对外地址"配置：占位里的 OpenUrl / RestoreUrl 不能再写 localhost（现场 bug：占位 OpenUrl=http://localhost:5000，用户点开等于指向自己机器）。
#>
[CmdletBinding()]
param(
    [string]$AppDir = 'C:\SharePointMonitoring\Api',
    [string]$PublicBaseUrl = 'http://192.0.2.3:5000',
    [string]$AppPool = 'MonitoringCenterPool',
    [string]$LogFile = 'C:\SharePointMonitoring\tools\center-urls.log'
)
$lines = New-Object System.Collections.Generic.List[string]
function W([string]$m) { $lines.Add($m) | Out-Null; Write-Host $m }
try {
    $p = Join-Path $AppDir 'appsettings.json'
    $json = Get-Content $p -Raw -Encoding UTF8 | ConvertFrom-Json
    function SetProp($obj, [string]$name, $value) {
        if ($obj.PSObject.Properties.Name -contains $name) { $obj.$name = $value }
        else { $obj | Add-Member -NotePropertyName $name -NotePropertyValue $value }
    }
    SetProp $json.Archive 'OpenUrlBase' "$PublicBaseUrl/api/archive/open"
    SetProp $json.Archive 'RestoreUrlBase' "$PublicBaseUrl/#/restore"
    ($json | ConvertTo-Json -Depth 12) | Set-Content -LiteralPath $p -Encoding UTF8
    W ('Archive.OpenUrlBase = ' + $json.Archive.OpenUrlBase)
    W ('Archive.RestoreUrlBase = ' + $json.Archive.RestoreUrlBase)
    Import-Module WebAdministration -ErrorAction Stop
    Restart-WebAppPool -Name $AppPool
    Start-Sleep -Seconds 10
    try { $h = Invoke-RestMethod "$PublicBaseUrl/health" -TimeoutSec 20; W ('health=' + $h.status) } catch { W ('health ERR ' + $_.Exception.Message) }
} catch { W ('!! ' + $_.Exception.Message) } finally { W 'center-urls-done'; $lines | Set-Content -LiteralPath $LogFile -Encoding UTF8 }
