<#
.SYNOPSIS
重写中心 Api/Worker 的 appsettings.json（现场值），用于"部署被中断导致配置被模板覆盖"的自救。

.DESCRIPTION
现场事故（2026-09-19）：一次部署在"停服务"处中断，目录变成半新半旧 → 下一次部署把**模板配置**
（含 ${SP_DB_SERVER} 占位符）当成"现场配置"保留下来 → 服务启动即崩（ResolveDb 抛"连接串包含未设置的变量"）。
本脚本用显式参数重写关键字段（连接串/存储根/监听地址），不碰其它键；随后重启服务并自检。

.NOTES
口令经参数传入，只写服务器本地文件，不落仓库。
#>
[CmdletBinding()]
param(
    [string]$ApiDir = 'C:\SharePointMonitoring\Api',
    [string]$WorkerDir = 'C:\SharePointMonitoring\Worker',
    [Parameter(Mandatory = $true)][string]$ConnectionString,
    [string]$SharePointRoot = 'C:\SharePointMonitoring\sp-root',
    [string]$StorageRoot = 'C:\SharePointMonitoring\Archive',
    [string]$Urls = 'http://0.0.0.0:5000',
    [string]$ApiService = 'SharePointMonitoring.Api',
    [string]$WorkerService = 'SharePointMonitoring.Worker',
    [switch]$SkipRestart,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\fix-appsettings.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}
foreach ($dir in @($ApiDir, $WorkerDir)) {
    $f = Join-Path $dir 'appsettings.json'
    if (-not (Test-Path -LiteralPath $f)) { W "跳过（不存在）：$f"; continue }
    $json = Get-Content -LiteralPath $f -Raw -Encoding UTF8 | ConvertFrom-Json
    if (-not $json.Monitoring) { $json | Add-Member -NotePropertyName Monitoring -NotePropertyValue ([pscustomobject]@{}) -Force }
    $json.Monitoring.ConnectionString = $ConnectionString
    if (-not $json.Archive) { $json | Add-Member -NotePropertyName Archive -NotePropertyValue ([pscustomobject]@{}) -Force }
    $json.Archive.SharePointRoot = $SharePointRoot
    $json.Archive.StorageRoot = $StorageRoot
    if ($json.Urls) { $json.Urls = $Urls } else { $json | Add-Member -NotePropertyName Urls -NotePropertyValue $Urls -Force }
    Copy-Item -LiteralPath $f -Destination ($f + '.fixedbak') -Force
    ($json | ConvertTo-Json -Depth 8) | Set-Content -LiteralPath $f -Encoding UTF8
    $cs = (Get-Content -LiteralPath $f -Raw -Encoding UTF8 | ConvertFrom-Json).Monitoring.ConnectionString
    W ("{0} 已重写：{1}" -f $f, ($cs -replace 'Password=[^;]+', 'Password=***'))
}
if (-not $SkipRestart) {
    foreach ($svc in @($ApiService, $WorkerService)) {
        Restart-Service -Name $svc -Force -ErrorAction Continue
    }
    Start-Sleep -Seconds 12
    foreach ($svc in @($ApiService, $WorkerService)) { W ("{0} = {1}" -f $svc, (Get-Service $svc -ErrorAction SilentlyContinue).Status) }
    try {
        $r = Invoke-WebRequest -Uri 'http://127.0.0.1:5000/health' -UseBasicParsing -TimeoutSec 20
        W ("health = {0} {1}" -f [int]$r.StatusCode, ([string]$r.Content).Trim())
    } catch { W ("health 失败：" + $_.Exception.Message) }
}
W 'fix-appsettings-done'
