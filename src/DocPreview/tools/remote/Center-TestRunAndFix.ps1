<#
.SYNOPSIS
① 直接在目标机上跑一次 Monitoring.Api.exe（隔离验证应用本身能不能起）；
② 若可起，则把 IIS 托管改成 out-of-process 并回收验证。
#>
[CmdletBinding()]
param(
    [string]$AppDir = 'C:\SharePointMonitoring\Api',
    [int]$TestPort = 5099,
    [string]$AppPool = 'MonitoringCenterPool',
    [int]$CenterPort = 5000,
    [string]$LogFile = 'C:\SharePointMonitoring\tools\center-testrun.log'
)

$lines = New-Object System.Collections.Generic.List[string]
function Say([string]$t) { $lines.Add($t) | Out-Null; Write-Host $t }
function Save() { $lines | Set-Content -LiteralPath $LogFile -Encoding UTF8 }
function Probe([string]$url) {
    try { $r = Invoke-WebRequest $url -UseBasicParsing -TimeoutSec 20 -Headers @{ 'X-User' = 'CONTOSO\svc-monitoring' }; return 'HTTP ' + $r.StatusCode + ' ' + $r.Content.Substring(0,[Math]::Min(160,$r.Content.Length)) }
    catch { $resp = $_.Exception.Response; if ($resp) { return 'HTTP ' + [int]$resp.StatusCode }; return 'ERR ' + $_.Exception.Message }
}

try {
    Say "== 直跑 exe + 修 IIS 托管 $(Get-Date -Format 'HH:mm:ss') =="
    Say ('DOTNET_ROOT = ' + $env:DOTNET_ROOT)
    Say ('机器级 DOTNET_ROOT = ' + [Environment]::GetEnvironmentVariable('DOTNET_ROOT','Machine'))
    Say ('目录里有 hostfxr.dll = ' + (Test-Path (Join-Path $AppDir 'hostfxr.dll')))
    Save

    Say "-- ① 直接跑 $TestPort --"
    $exe = Join-Path $AppDir 'Monitoring.Api.exe'
    $p = Start-Process -FilePath $exe -ArgumentList @('--urls', "http://127.0.0.1:$TestPort") `
        -WorkingDirectory $AppDir -PassThru -WindowStyle Hidden `
        -RedirectStandardOutput (Join-Path $AppDir 'logs\testrun.out.log') `
        -RedirectStandardError (Join-Path $AppDir 'logs\testrun.err.log')
    $ok = $false
    foreach ($i in 1..15) {
        Start-Sleep -Seconds 3
        $r = Probe "http://127.0.0.1:$TestPort/health"
        if ($r -like 'HTTP 200*') { Say ('  直跑成功：' + $r); $ok = $true; break }
    }
    if (-not $ok) {
        Say '  直跑失败，日志：'
        Get-Content (Join-Path $AppDir 'logs\testrun.out.log') -Tail 25 -ErrorAction SilentlyContinue | ForEach-Object { Say ('    ' + $_) }
        Get-Content (Join-Path $AppDir 'logs\testrun.err.log') -Tail 15 -ErrorAction SilentlyContinue | ForEach-Object { Say ('    E ' + $_) }
    }
    try { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue } catch { }
    Save

    if (-not $ok) { Say '应用本身起不来，先解决运行时问题'; return }

    Say '-- ② 切 out-of-process --'
    $webConfig = Join-Path $AppDir 'web.config'
    $doc = New-Object System.Xml.XmlDocument
    $doc.Load($webConfig)
    $node = $doc.SelectSingleNode('//aspNetCore')
    $node.SetAttribute('processPath', '.\Monitoring.Api.exe')
    if ($node.GetAttributeNode('arguments')) { $node.RemoveAttribute('arguments') }
    $node.SetAttribute('hostingModel', 'outofprocess')
    $doc.Save($webConfig)
    Say ('  ' + $node.OuterXml)

    Import-Module WebAdministration -ErrorAction Stop
    Set-ItemProperty "IIS:\AppPools\$AppPool" managedRuntimeVersion ''
    Restart-WebAppPool -Name $AppPool
    Start-Sleep -Seconds 15
    foreach ($u in @('/health', '/api/archive/items?status=Archived')) {
        Say ("  http://localhost:$CenterPort$u → " + (Probe "http://localhost:$CenterPort$u"))
    }
    Save
} catch { Say ('!! ' + $_.Exception.Message) } finally { Say 'done'; Save }
