<# 抓归档中心 IIS 500 的当前真因：响应正文 + 新 stdout + ANCM 事件。 #>
[CmdletBinding()]
param(
    [string]$AppDir = 'C:\SharePointMonitoring\Api',
    [int]$Port = 5000,
    [string]$AppPool = 'MonitoringCenterPool',
    [string]$LogFile = 'C:\SharePointMonitoring\tools\center-diag500.log'
)
$lines = New-Object System.Collections.Generic.List[string]
function Say([string]$t) { $lines.Add($t) | Out-Null; Write-Host $t }

try {
    Say "== 中心 500 诊断 $(Get-Date -Format 'HH:mm:ss') =="
    $req = [System.Net.HttpWebRequest]::Create("http://localhost:$Port/health")
    $req.Timeout = 30000; $req.Headers.Add('X-User', 'CONTOSO\svc-monitoring')
    try {
        $r = $req.GetResponse(); $sr = New-Object IO.StreamReader($r.GetResponseStream())
        Say ('HTTP ' + [int]$r.StatusCode + ' ' + $sr.ReadToEnd().Substring(0,200))
    } catch [System.Net.WebException] {
        $resp = $_.Exception.Response
        if ($resp) {
            $sr = New-Object IO.StreamReader($resp.GetResponseStream())
            $t = [regex]::Replace($sr.ReadToEnd(), '<[^>]+>', ' '); $t = [regex]::Replace($t, '\s{2,}', ' | ')
            Say ('HTTP ' + [int]$resp.StatusCode + ' :: ' + $t.Trim().Substring(0, [Math]::Min(600, $t.Trim().Length)))
        } else { Say ('ERR ' + $_.Exception.Message) }
    }

    Say '-- 目录事实 --'
    foreach ($f in 'Monitoring.Api.exe','Monitoring.Api.dll','Monitoring.Api.runtimeconfig.json','appsettings.json','web.config','wwwroot\index.html','aspnetcorev2_inprocess.dll') {
        $p = Join-Path $AppDir $f
        Say ("  {0,-40} {1}" -f $f, (Test-Path $p))
    }
    Say ('  AppPool=' + (Get-ItemProperty "IIS:\AppPools\$AppPool" -ErrorAction SilentlyContinue).State)
    Say '  web.config:'; Get-Content (Join-Path $AppDir 'web.config') -Raw | ForEach-Object { Say ('    ' + ($_ -replace "`r?`n", ' ')) }

    Say '-- 最新 stdout（只看今天新写的）--'
    $so = Get-ChildItem (Join-Path $AppDir 'logs\stdout*') -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if ($so) { Say ('  ' + $so.FullName + '  ' + $so.LastWriteTime + '  ' + $so.Length + 'B'); Get-Content $so.FullName -Tail 25 | ForEach-Object { Say ('    ' + $_) } }
    else { Say '  （无 stdout）' }

    Say '-- ANCM 事件（最近 6 分钟）--'
    Get-WinEvent -FilterHashtable @{ LogName='Application'; ProviderName='IIS AspNetCore Module V2'; StartTime=(Get-Date).AddMinutes(-6) } -ErrorAction SilentlyContinue |
        Select-Object -First 8 | ForEach-Object { Say ('  [' + $_.TimeCreated.ToString('HH:mm:ss') + '] ' + ($_.Message -replace "`r?`n", ' ')) }
} catch { Say ('!! ' + $_.Exception.Message) } finally { Say 'done'; $lines | Set-Content -LiteralPath $LogFile -Encoding UTF8 }
