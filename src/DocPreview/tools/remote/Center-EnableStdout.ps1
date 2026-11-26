<# 打开归档中心的 stdout 日志（排障用），并回收应用池。 #>
[CmdletBinding()]
param(
    [string]$AppDir = 'C:\SharePointMonitoring\Api',
    [string]$AppPool = 'MonitoringCenterPool',
    [string]$LogFile = 'C:\SharePointMonitoring\tools\center-stdout-on.log'
)
$lines = New-Object System.Collections.Generic.List[string]
function Say([string]$t) { $lines.Add($t) | Out-Null; Write-Host $t }
try {
    $wc = Join-Path $AppDir 'web.config'
    $doc = New-Object System.Xml.XmlDocument
    $doc.Load($wc)
    $node = $doc.SelectSingleNode('//aspNetCore')
    $node.SetAttribute('stdoutLogEnabled', 'true')
    $node.SetAttribute('stdoutLogFile', '.\logs\stdout')
    $doc.Save($wc)
    Say ('web.config: ' + $node.OuterXml)
    Import-Module WebAdministration -ErrorAction Stop
    New-Item -ItemType Directory -Path (Join-Path $AppDir 'logs') -Force | Out-Null
    & icacls.exe (Join-Path $AppDir 'logs') /grant "IIS AppPool\${AppPool}:(OI)(CI)(M)" | Out-Null
    Restart-WebAppPool -Name $AppPool
    Start-Sleep -Seconds 8
    try { $r = Invoke-WebRequest "http://localhost:5000/health" -UseBasicParsing -TimeoutSec 30 -Headers @{ 'X-User' = 'CONTOSO\svc-monitoring' }; Say ('health → HTTP ' + $r.StatusCode) } catch { Say ('health ERR ' + $_.Exception.Message) }
} catch { Say ('!! ' + $_.Exception.Message) } finally { Say 'done'; $lines | Set-Content -LiteralPath $LogFile -Encoding UTF8 }
