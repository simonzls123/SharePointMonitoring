<#
.SYNOPSIS
目标机安装 .NET 8 Hosting Bundle（归档中心是 net8.0 框架依赖发布），装完回收应用池并自检。
#>
[CmdletBinding()]
param(
    [string]$Url = 'https://builds.dotnet.microsoft.com/dotnet/aspnetcore/Runtime/8.0.30/dotnet-hosting-8.0.30-win.exe',
    [string]$AppPool = 'MonitoringCenterPool',
    [int]$CenterPort = 5000,
    [string]$AppDir = 'C:\SharePointMonitoring\Api',
    [string]$LogFile = 'C:\SharePointMonitoring\tools\dotnet8-install.log'
)

$lines = New-Object System.Collections.Generic.List[string]
function Say([string]$t) { $lines.Add($t) | Out-Null; Write-Host $t }
function Save() { $lines | Set-Content -LiteralPath $LogFile -Encoding UTF8 }
function Probe([string]$url) {
    try { $r = Invoke-WebRequest $url -UseBasicParsing -TimeoutSec 60 -Headers @{ 'X-User' = 'CONTOSO\svc-monitoring' }; return 'HTTP ' + $r.StatusCode + ' ' + $r.Content.Substring(0,[Math]::Min(160,$r.Content.Length)) }
    catch { $resp = $_.Exception.Response; if ($resp) { return 'HTTP ' + [int]$resp.StatusCode }; return 'ERR ' + $_.Exception.Message }
}

try {
    Say "== 装 .NET 8 Hosting Bundle $(Get-Date -Format 'HH:mm:ss') =="
    $dir = 'C:\SharePointMonitoring\Api\.installers'
    New-Item -ItemType Directory -Path $dir -Force | Out-Null
    $exe = Join-Path $dir (Split-Path $Url -Leaf)
    if (-not (Test-Path $exe)) {
        [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
        $sw = [Diagnostics.Stopwatch]::StartNew()
        Invoke-WebRequest -Uri $Url -OutFile $exe -UseBasicParsing -TimeoutSec 3600
        $sw.Stop()
        Say ("下载完成 {0:N1} MB / {1:N0}s" -f ((Get-Item $exe).Length / 1MB), $sw.Elapsed.TotalSeconds)
    } else { Say '安装包已存在' }
    Save

    $p = Start-Process -FilePath $exe -ArgumentList @('/install', '/quiet', '/norestart') -Wait -PassThru -WindowStyle Hidden
    Say ("安装退出码 = $($p.ExitCode)（0 成功 / 3010 需重启）")
    Start-Sleep -Seconds 5
    Say ((& dotnet --list-runtimes 2>&1 | Where-Object { $_ -match 'Microsoft\.(NETCore|AspNetCore)\.App 8\.' }) -join "`n")
    Save

    Import-Module WebAdministration -ErrorAction SilentlyContinue
    Restart-WebAppPool -Name $AppPool -ErrorAction SilentlyContinue
    Start-Sleep -Seconds 12

    Say '-- 中心自检 --'
    foreach ($u in @('/health', '/api/archive/items?status=Archived')) {
        Say ("  http://localhost:$CenterPort$u → " + (Probe "http://localhost:$CenterPort$u"))
    }
    $so = Get-ChildItem (Join-Path $AppDir 'logs\stdout*') -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if ($so) { Say '-- stdout 尾 --'; Get-Content $so.FullName -Tail 15 | ForEach-Object { Say ('  ' + $_) } }
} catch {
    Say ('!! 失败：' + $_.Exception.Message)
} finally {
    Say 'done'
    Save
}
