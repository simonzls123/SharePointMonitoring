<# 只替换 DocPreview 的 DocPreview.dll（停站点→覆盖→起站点→自检）。 #>
[CmdletBinding()]
param(
    [string]$DropDir = 'C:\SharePointMonitoring\_drop\dp-one',
    [string]$AppDir = 'C:\WebApps\DocPreview',
    [string]$AppPool = 'DocPreviewPool',
    [string]$SiteName = 'DocPreview',
    [int]$Port = 8080,
    [string]$LogFile = 'C:\SharePointMonitoring\tools\dp-one.log'
)
$lines = New-Object System.Collections.Generic.List[string]
function Say([string]$t) { $lines.Add($t) | Out-Null; Write-Host $t }
try {
    Say "== 替换 DocPreview.dll $(Get-Date -Format 'HH:mm:ss') =="
    Import-Module WebAdministration -ErrorAction Stop
    Stop-Website -Name $SiteName -ErrorAction SilentlyContinue
    Stop-WebAppPool -Name $AppPool -ErrorAction SilentlyContinue
    Start-Sleep -Seconds 4
    foreach ($f in Get-ChildItem $DropDir -File) {
        Copy-Item $f.FullName (Join-Path $AppDir $f.Name) -Force
        Say ('  覆盖 ' + $f.Name + ' (' + [math]::Round($f.Length / 1KB) + ' KB)')
    }
    Start-WebAppPool -Name $AppPool -ErrorAction SilentlyContinue
    Start-Website -Name $SiteName
    Start-Sleep -Seconds 12
    try { $h = Invoke-RestMethod "http://127.0.0.1:$Port/health" -TimeoutSec 20; Say ('  health=' + $h.status + ' conversion=' + $h.conversion.enabled) } catch { Say ('  health ERR ' + $_.Exception.Message) }
} catch { Say ('!! ' + $_.Exception.Message) } finally { Say 'done'; $lines | Set-Content -LiteralPath $LogFile -Encoding UTF8 }
