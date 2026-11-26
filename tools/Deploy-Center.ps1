<#
.SYNOPSIS
在中心服务器上部署/回滚 Monitoring.Api（含前端 wwwroot）与 Monitoring.Worker。

.DESCRIPTION
按"先停服务 → 备份旧目录（改名，不删除）→ 铺设新文件 → 保留现场 appsettings.json → 起服务 → 健康检查"执行，
失败可 -Action rollback 回退到最近一次备份。脚本在中心服务器本地运行（由 tools/Run-OnSharePoint.ps1 投送执行）。

.EXAMPLE
# 1) 本机发布到 stage-center\{api,worker,web}，拷到服务器；
# 2) 服务器本地执行：
.\Deploy-Center.ps1 -Action deploy -StageDir C:\SharePointMonitoring\stage-center
.\Deploy-Center.ps1 -Action status
.\Deploy-Center.ps1 -Action rollback
#>
[CmdletBinding()]
param(
    [ValidateSet('deploy', 'status', 'rollback')][string]$Action = 'deploy',
    [string]$StageDir = 'C:\SharePointMonitoring\stage-center',
    [string]$ApiDir = 'C:\SharePointMonitoring\Api',
    [string]$WorkerDir = 'C:\SharePointMonitoring\Worker',
    [string]$ApiService = 'SharePointMonitoring.Api',
    [string]$WorkerService = 'SharePointMonitoring.Worker',
    # 中心侧 LocalFile 网关的 SharePointRoot：**必须**是服务账号（默认 LocalSystem）可写的目录。
    # 现场事故（2026-09-19）：配置成 D:\SharePointData（服务不可写）→ 依赖该网关的归档接口全部 500。
    [string]$ArchiveSharePointRoot = 'C:\SharePointMonitoring\sp-root',
    [switch]$SkipWorker,
    [switch]$SkipWeb,
    [switch]$SkipConfigFix,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\deploy-center.log'
)

$ErrorActionPreference = 'Continue'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}

$root = [System.IO.Path]::GetFullPath('C:\SharePointMonitoring').TrimEnd('\')
function Assert-UnderRoot([string]$p) {
    $full = [System.IO.Path]::GetFullPath($p).TrimEnd('\')
    if (-not $full.StartsWith($root + '\', [StringComparison]::OrdinalIgnoreCase)) {
        throw "拒绝操作 $root 之外的目标：$full"
    }
    return $full
}
function Stop-Svc([string]$name) {
    $svc = Get-Service -Name $name -ErrorAction SilentlyContinue
    if (-not $svc) { W "服务不存在：$name"; return }
    if ($svc.Status -ne 'Stopped') {
        W "停止服务 $name …"
        Stop-Service -Name $name -Force -ErrorAction SilentlyContinue
        (Get-Service -Name $name).WaitForStatus('Stopped', [TimeSpan]::FromSeconds(60))
    }
    W "$name = $((Get-Service -Name $name).Status)"
}
function Start-Svc([string]$name) {
    $svc = Get-Service -Name $name -ErrorAction SilentlyContinue
    if (-not $svc) { W "服务不存在：$name"; return }
    if ($svc.Status -ne 'Running') { Start-Service -Name $name }
    (Get-Service -Name $name).WaitForStatus('Running', [TimeSpan]::FromSeconds(60))
    W "$name = $((Get-Service -Name $name).Status)"
}
<#
 停服务后可能残留"孤儿进程"继续占用目录里的 dll（服务被强制停止/进程脱离时会发生），
本次现场就遇到：服务已 Stopped 但 dotnet 进程仍在监听 5000 → robocopy 部分失败、目录半新半旧。
因此这里按"命令行指向目标目录"精确清理，避免误杀无关进程。
#>
function Stop-Stragglers([string]$dir, [string]$logTag) {
    $full = [System.IO.Path]::GetFullPath($dir)
    $killed = 0
    foreach ($p in (Get-CimInstance Win32_Process -ErrorAction SilentlyContinue)) {
        if ($p.ProcessId -eq $PID) { continue }
        $cl = $p.CommandLine
        if ([string]::IsNullOrWhiteSpace($cl)) { continue }
        if ($cl -like "*$full*") {
            W ("[$logTag] 清理残留进程 PID={0}：{1}" -f $p.ProcessId, $cl)
            Stop-Process -Id $p.ProcessId -Force -ErrorAction SilentlyContinue
            $killed++
        }
    }
    if ($killed -gt 0) { Start-Sleep -Seconds 2; W "[$logTag] 已清理 $killed 个残留进程" }
}
function Test-ConfigUsable([string]$file) {
    if (-not (Test-Path -LiteralPath $file)) { return $false }
    try {
        $j = Get-Content -LiteralPath $file -Raw -Encoding UTF8 | ConvertFrom-Json
        $cs = $j.Monitoring.ConnectionString
        if ([string]::IsNullOrWhiteSpace($cs)) { return $false }
        # 模板配置含 ${SP_DB_SERVER} 这类占位符：一旦被当成"现场配置"保留，服务启动即崩（现场事故）
        if ($cs -match '\$\{') { return $false }
        return $true
    } catch { return $false }
}
function Find-UsableBackupConfig([string]$dirName, [string]$configName) {
    $parent = 'C:\SharePointMonitoring'
    $bak = Get-ChildItem -LiteralPath $parent -Directory -Filter "$dirName.bak-*" -ErrorAction SilentlyContinue |
        Sort-Object Name -Descending
    foreach ($b in $bak) {
        $f = Join-Path $b.FullName $configName
        if (Test-ConfigUsable $f) { return $f }
    }
    return $null
}
function Invoke-Robocopy([string]$src, [string]$dst, [string[]]$extra = @()) {
    W "robocopy $src → $dst"
    $rcArgs = @($src, $dst, '/E', '/NFL', '/NDL', '/NJH', '/NJS', '/R:2', '/W:2') + $extra
    & robocopy @rcArgs | Out-Null
    $code = $LASTEXITCODE
    W "robocopy 退出码 $code（0-7 为成功）"
    if ($code -ge 8) { throw "robocopy 失败：$code" }
}
function Get-Health([string]$url) {
    try {
        $r = Invoke-WebRequest -Uri $url -UseBasicParsing -TimeoutSec 20
        $text = ([string]$r.Content).Trim()
        if ($text.Length -gt 240) { $text = $text.Substring(0, 240) + '…（截断）' }
        return "$($r.StatusCode) $text"
    } catch { return "FAIL " + $_.Exception.Message }
}

function Ensure-WritableDir([string]$p) {
    if (-not (Test-Path -LiteralPath $p)) { New-Item -ItemType Directory -Path $p -Force | Out-Null }
    $probe = Join-Path $p ('.write-test-{0}.tmp' -f ([guid]::NewGuid().ToString('N')))
    try {
        Set-Content -LiteralPath $probe -Value 'ok' -Encoding ASCII
        Remove-Item -LiteralPath $probe -Force
        W "$p 可写 ✔"
    } catch {
        W "$p 不可写：$($_.Exception.Message)（服务账号将无法使用该网关根目录）"
    }
}
function Set-SharePointRoot([string]$file, [string]$root) {
    if (-not (Test-Path -LiteralPath $file)) { W "跳过（不存在）：$file"; return }
    $text = Get-Content -LiteralPath $file -Raw -Encoding UTF8
    if ($text -notmatch '"SharePointRoot"\s*:\s*"') { W "$(Split-Path -Leaf $file)：没有 Archive:SharePointRoot 配置，跳过"; return }
    $new = [regex]::Replace($text, '("SharePointRoot"\s*:\s*")[^"]*(")', ('${1}' + $root.Replace('\', '\\') + '${2}'))
    if ($new -ne $text) {
        Set-Content -LiteralPath $file -Value $new -Encoding UTF8 -NoNewline
        W "已设置 $(Split-Path -Leaf $file)：Archive:SharePointRoot = $root"
    } else { W "$(Split-Path -Leaf $file)：SharePointRoot 已是 $root" }
}

if ($Action -eq 'status') {
    foreach ($p in @($ApiDir, $WorkerDir)) {
        $full = Assert-UnderRoot $p
        if (Test-Path -LiteralPath $full) {
            $dll = Get-ChildItem -LiteralPath $full -Filter 'Monitoring.*.dll' -ErrorAction SilentlyContinue |
                Sort-Object LastWriteTime -Descending | Select-Object -First 1
            W ("{0} | 最新 dll={1} ({2})" -f $full, $dll.Name, $dll.LastWriteTime)
        } else { W "$full 不存在" }
    }
    foreach ($s in @($ApiService, $WorkerService)) {
        $svc = Get-Service -Name $s -ErrorAction SilentlyContinue
        W ("{0} = {1}" -f $s, ($(if ($svc) { $svc.Status } else { '未安装' })))
    }
    foreach ($f in @((Join-Path $ApiDir 'appsettings.json'), (Join-Path $WorkerDir 'appsettings.json'))) {
        if (Test-Path -LiteralPath $f) {
            $m = [regex]::Match((Get-Content -LiteralPath $f -Raw -Encoding UTF8), '"SharePointRoot"\s*:\s*"([^"]*)"')
            if ($m.Success) { W ("{0} SharePointRoot = {1}" -f (Split-Path -Leaf $f), $m.Groups[1].Value) }
        }
    }
    W ("health = " + (Get-Health 'http://127.0.0.1:5000/health'))
    W "deploy-center-done"
    return
}

if ($Action -eq 'rollback') {
    Stop-Svc $ApiService
    if (-not $SkipWorker) { Stop-Svc $WorkerService }
    $stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
    foreach ($target in @($ApiDir, $WorkerDir)) {
        $full = Assert-UnderRoot $target
        $parent = Split-Path -Parent $full
        $leaf = Split-Path -Leaf $full
        $bak = Get-ChildItem -LiteralPath $parent -Directory -Filter "$leaf.bak-*" -ErrorAction SilentlyContinue |
            Sort-Object Name -Descending | Select-Object -First 1
        if (-not $bak) { W "$full 没有可回退的备份"; continue }
        $keep = Join-Path $parent "$leaf.bad-$stamp"
        W "回退：$full → $keep，$($bak.FullName) → $full"
        Move-Item -LiteralPath $full -Destination $keep
        Move-Item -LiteralPath $bak.FullName -Destination $full
    }
    Start-Svc $ApiService
    if (-not $SkipWorker) { Start-Svc $WorkerService }
    Start-Sleep -Seconds 8
    W ("health = " + (Get-Health 'http://127.0.0.1:5000/health'))
    W "deploy-center-done"
    return
}

# ---------------- deploy ----------------
$stage = Assert-UnderRoot $StageDir
$stageApi = Join-Path $stage 'api'
$stageWorker = Join-Path $stage 'worker'
$stageWeb = Join-Path $stage 'web'
if (-not (Test-Path -LiteralPath (Join-Path $stageApi 'Monitoring.Api.dll'))) { throw "暂存目录缺少 Api：$stageApi" }

$apiFull = Assert-UnderRoot $ApiDir
$workerFull = Assert-UnderRoot $WorkerDir
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'

# 部署前先把"现场配置"确认好：模板/占位符配置绝不能被当成现场配置保留（否则新服务起不来）
$configFallback = @{}
foreach ($pair in @(@($apiFull, 'Api', 'api'), @($workerFull, 'Worker', 'worker'))) {
    $dir = $pair[0]; $dirName = $pair[1]; $tag = $pair[2]
    $cfg = Join-Path $dir 'appsettings.json'
    if (Test-ConfigUsable $cfg) { continue }
    if (-not (Test-Path -LiteralPath $cfg)) { continue }
    $found = Find-UsableBackupConfig $dirName 'appsettings.json'
    if ($found) {
        $configFallback[$tag] = Get-Content -LiteralPath $found -Raw -Encoding UTF8
        W "警告：$cfg 不可用（含占位符或解析失败）→ 将改用备份 $found 的配置"
    } else {
        throw "拒绝部署：$cfg 不可用且找不到可用的备份配置（先修好连接串再部署）"
    }
}

Stop-Svc $ApiService
if (-not $SkipWorker) { Stop-Svc $WorkerService }
Stop-Stragglers $ApiDir 'api'
if (-not $SkipWorker) { Stop-Stragglers $WorkerDir 'worker' }

# 备份现场配置（appsettings*.json），部署后覆盖回新目录
$savedConfigs = @{}
foreach ($pair in @(@($apiFull, 'api'), @($workerFull, 'worker'))) {
    $dir = $pair[0]
    if (-not (Test-Path -LiteralPath $dir)) { continue }
    foreach ($f in (Get-ChildItem -LiteralPath $dir -Filter 'appsettings*.json' -ErrorAction SilentlyContinue)) {
        $savedConfigs["$($pair[1])|$($f.Name)"] = Get-Content -LiteralPath $f.FullName -Raw -Encoding UTF8
    }
}

# Api
$apiBak = Join-Path (Split-Path -Parent $apiFull) "Api.bak-$stamp"
if (Test-Path -LiteralPath $apiFull) {
    W "备份旧 Api：$apiBak"
    Move-Item -LiteralPath $apiFull -Destination $apiBak
}
New-Item -ItemType Directory -Path $apiFull -Force | Out-Null
Invoke-Robocopy $stageApi $apiFull
if (-not $SkipWeb) {
    if (Test-Path -LiteralPath (Join-Path $stageWeb 'index.html')) {
        Invoke-Robocopy $stageWeb (Join-Path $apiFull 'wwwroot') @('/MIR')
    } else { W "暂存目录没有 web 前端，跳过 wwwroot 更新" }
}
foreach ($k in $savedConfigs.Keys) {
    if ($k -like 'api|*') {
        $name = $k.Split('|')[1]
        # appsettings.json 若被判为不可用（占位符/解析失败），用备份里的可用配置兜底
        $value = $savedConfigs[$k]
        if ($name -eq 'appsettings.json' -and $configFallback.ContainsKey('api')) { $value = $configFallback['api'] }
        Set-Content -LiteralPath (Join-Path $apiFull $name) -Value $value -Encoding UTF8 -NoNewline
        W "保留现场配置 api\$name"
    }
}
if (-not (Test-ConfigUsable (Join-Path $apiFull 'appsettings.json'))) {
    W '配置校验未通过（api\appsettings.json 仍含占位符）——已回滚服务启动，请人工检查'
    throw 'api appsettings 校验失败'
}
W '配置校验通过：api\appsettings.json'

if (-not $SkipConfigFix) {
    Ensure-WritableDir $ArchiveSharePointRoot
    Set-SharePointRoot (Join-Path $apiFull 'appsettings.json') $ArchiveSharePointRoot
}

# Worker
if (-not $SkipWorker) {
    if (-not (Test-Path -LiteralPath (Join-Path $stageWorker 'Monitoring.Worker.dll'))) { W "暂存目录缺少 Worker，跳过" }
    else {
        $workerBak = Join-Path (Split-Path -Parent $workerFull) "Worker.bak-$stamp"
        if (Test-Path -LiteralPath $workerFull) {
            W "备份旧 Worker：$workerBak"
            Move-Item -LiteralPath $workerFull -Destination $workerBak
        }
        New-Item -ItemType Directory -Path $workerFull -Force | Out-Null
        Invoke-Robocopy $stageWorker $workerFull
        foreach ($k in $savedConfigs.Keys) {
            if ($k -like 'worker|*') {
                $name = $k.Split('|')[1]
                $value = $savedConfigs[$k]
                if ($name -eq 'appsettings.json' -and $configFallback.ContainsKey('worker')) { $value = $configFallback['worker'] }
                Set-Content -LiteralPath (Join-Path $workerFull $name) -Value $value -Encoding UTF8 -NoNewline
                W "保留现场配置 worker\$name"
            }
        }
        if (-not $SkipConfigFix) { Set-SharePointRoot (Join-Path $workerFull 'appsettings.json') $ArchiveSharePointRoot }
    }
}

Start-Svc $ApiService
if (-not $SkipWorker) { Start-Svc $WorkerService }
Start-Sleep -Seconds 10
W ("health = " + (Get-Health 'http://127.0.0.1:5000/health'))
W ("policies = " + (Get-Health 'http://127.0.0.1:5000/api/archive/policies'))
W ("open-audit/stats = " + (Get-Health 'http://127.0.0.1:5000/api/archive/open-audit/stats?windowHours=24'))
W "deploy-center-done"
