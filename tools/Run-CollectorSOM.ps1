# 在 SharePoint 服务器上运行 SOM 版 Access.Collector（审计源）并重复 N 轮。ASCII-only。
param(
    [string]$InstallDir = 'C:\SharePointMonitoring\CollectorSom',
    [string]$ConfigPath = 'C:\SharePointMonitoring\CollectorSom\accesscollector.config.json',
    [int]$Rounds = 3,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\collector-som.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}

$exe = Join-Path $InstallDir 'Access.Collector.exe'
if (-not (Test-Path $exe)) { W "FATAL: 未找到 $exe"; exit 2 }
W ("SOM 版采集器：{0}（配置 {1}，共 {2} 轮）" -f $exe, $ConfigPath, $Rounds)

for ($i = 1; $i -le $Rounds; $i++) {
    $out = & $exe --console --once --config $ConfigPath 2>&1
    W ("第 {0} 轮输出：" -f $i)
    foreach ($line in $out) { W ("  " + $line) }
    Start-Sleep -Seconds 2
}
W 'done'
