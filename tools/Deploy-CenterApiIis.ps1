<#
.SYNOPSIS
中心 API（IIS 站点 SharePointMonitoring / 应用池 MonitoringCenterPool）就地升级。

.DESCRIPTION
在中心服务器本地执行（由 tools/Run-OnSharePoint.ps1 投送）。顺序：
停应用池 → 清理指向 Api 目录的残留进程 → 旧目录改名备份（Api.bak-<时间戳>，不删除）
→ 铺新发布文件 → 从备份还原现场 appsettings*.json / web.config / wwwroot → 起应用池 → 健康检查。

与 tools/Deploy-Center.ps1 的区别：那个脚本会把 wwwroot 用 /MIR 覆盖（会删掉 hosting/、samples*、
sps-archived-open.js 等现场投放的文件）；本脚本只搬目录、不删现场文件，用于"只升 API"的场景。

.EXAMPLE
.\Deploy-CenterApiIis.ps1 -StageDir C:\SharePointMonitoring\stage-center-api-20260922
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$StageDir,
    [string]$ApiDir = 'C:\SharePointMonitoring\Api',
    [string]$PoolName = 'MonitoringCenterPool',
    [string]$HealthUrl = 'http://127.0.0.1:5000/health',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\deploy-center-api.log',
    [int]$HealthTimeoutSeconds = 90
)

$ErrorActionPreference = 'Continue'
$backupCreated = $false
$backupPath = $null
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}
# 失败原因必须落日志：否则日志只停在"=== 开始升级 ==="，运维看不出到底为什么没升级（现场踩过）
trap {
    W ("!!! 升级中止：" + $_.Exception.Message)
    W ("    at " + $_.InvocationInfo.PositionMessage)
    if ($backupCreated -and $backupPath -and (Test-Path -LiteralPath $backupPath)) {
        W ("!!! 自动回滚：恢复 " + $backupPath)
        try {
            if (Test-Path -LiteralPath $api) {
                $failed = "$api.failed-" + (Get-Date -Format 'yyyyMMdd-HHmmss')
                Move-Item -LiteralPath $api -Destination $failed -ErrorAction Stop
                W ("   失败目录保留： " + $failed)
            }
            Move-Item -LiteralPath $backupPath -Destination $api -ErrorAction Stop
            Start-CenterPool
            W "   已恢复旧 API 并启动应用池"
        } catch {
            W ("   !!! 自动回滚失败：" + $_.Exception.Message)
            W ("   手工回滚：Stop-WebAppPool MonitoringCenterPool; " +
               "Move-Item '" + $backupPath + "' '" + $api + "'; Start-WebAppPool MonitoringCenterPool")
        }
    }
    exit 1
}

$root = [System.IO.Path]::GetFullPath('C:\SharePointMonitoring').TrimEnd('\')
function Assert-UnderRoot([string]$p) {
    $full = [System.IO.Path]::GetFullPath($p).TrimEnd('\')
    if (-not $full.StartsWith($root + '\', [StringComparison]::OrdinalIgnoreCase)) {
        throw "拒绝操作 $root 之外的目标：$full"
    }
    return $full
}

function Test-Administrator {
    $id = [System.Security.Principal.WindowsIdentity]::GetCurrent()
    return (New-Object System.Security.Principal.WindowsPrincipal($id)).IsInRole(
        [System.Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Invoke-AppCmd([string]$commandLine) {
    $appcmd = "$env:windir\system32\inetsrv\appcmd.exe"
    if (-not (Test-Path -LiteralPath $appcmd)) { W "找不到 appcmd.exe"; return $false }
    $parts = @($commandLine -split '\s+' | Where-Object { $_ })
    & $appcmd @parts | ForEach-Object { W "  appcmd> $_" }
    return $true
}

function Stop-CenterPool {
    try {
        Import-Module WebAdministration -ErrorAction Stop
        Stop-WebAppPool -Name $PoolName -ErrorAction Stop
        W "应用池 $PoolName 已停止（WebAdministration）"
        return
    } catch { W "WebAdministration 停池失败：$($_.Exception.Message)" }
    Invoke-AppCmd "stop apppool /apppool.name:$PoolName" | Out-Null
}

function Start-CenterPool {
    try {
        Import-Module WebAdministration -ErrorAction Stop
        Start-WebAppPool -Name $PoolName -ErrorAction Stop
        W "应用池 $PoolName 已启动（WebAdministration）"
        return
    } catch { W "WebAdministration 起池失败：$($_.Exception.Message)" }
    Invoke-AppCmd "start apppool /apppool.name:$PoolName" | Out-Null
}

# 停池后可能还有脱离的 w3wp/dotnet 进程锁着 Api 目录里的 dll（现场踩过：服务已停但进程仍在）
function Stop-Stragglers([string]$dir) {
    $full = [System.IO.Path]::GetFullPath($dir)
    $killed = 0
    foreach ($p in (Get-CimInstance Win32_Process -ErrorAction SilentlyContinue)) {
        if ($p.ProcessId -eq $PID) { continue }
        $cl = $p.CommandLine
        if ([string]::IsNullOrWhiteSpace($cl)) { continue }
        if ($cl -like "*$full*") {
            W ("清理残留进程 PID={0}：{1}" -f $p.ProcessId, $cl)
            Stop-Process -Id $p.ProcessId -Force -ErrorAction SilentlyContinue
            $killed++
        }
    }
    if ($killed -gt 0) { Start-Sleep -Seconds 2; W "已清理 $killed 个残留进程" }
}

function Invoke-Robocopy([string]$src, [string]$dst) {
    W "robocopy $src → $dst"
    & robocopy $src $dst /E /NFL /NDL /NJH /NJS /R:2 /W:2 | Out-Null
    $code = $LASTEXITCODE
    W "robocopy 退出码 $code（0-7 为成功）"
    if ($code -ge 8) { throw "robocopy 失败：$code" }
}

function Get-Health([string]$url) {
    try {
        $r = Invoke-WebRequest -Uri $url -UseBasicParsing -TimeoutSec 20
        return "$($r.StatusCode) $(([string]$r.Content).Trim())"
    } catch { return "FAIL " + $_.Exception.Message }
}

W "=== 开始升级中心 API（stage=$StageDir, pool=$PoolName）==="
W ("管理员权限 = {0}" -f (Test-Administrator))
$stage = Assert-UnderRoot $StageDir
$api = Assert-UnderRoot $ApiDir
if (-not (Test-Path -LiteralPath (Join-Path $stage 'Monitoring.Api.dll'))) { throw "暂存目录缺少 Monitoring.Api.dll：$stage" }
if (-not (Test-Path -LiteralPath $api)) { throw "Api 目录不存在：$api" }

$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$bak = "$api.bak-$stamp"
$backupPath = $bak

Stop-CenterPool
Start-Sleep -Seconds 3
Stop-Stragglers $api

W "备份旧目录：$api → $bak"
Move-Item -LiteralPath $api -Destination $bak
$backupCreated = $true
New-Item -ItemType Directory -Path $api -Force | Out-Null
Invoke-Robocopy $stage $api

# 现场配置与现场投放的 wwwroot 文件必须保留（备份里取回，不删备份）
foreach ($name in @('appsettings.json', 'appsettings.Development.json', 'web.config')) {
    $src = Join-Path $bak $name
    if (Test-Path -LiteralPath $src) {
        Copy-Item -LiteralPath $src -Destination (Join-Path $api $name) -Force
        W "保留现场文件：$name"
    }
}
    $bakWww = Join-Path $bak 'wwwroot'
    if (Test-Path -LiteralPath $bakWww) {
        # 新发布里没有 wwwroot（前端由 web/dist 单独投放）；把现场的整目录取过来，避免丢掉 hosting/、samples*、sps-archived-open.js
        if (Test-Path -LiteralPath (Join-Path $api 'wwwroot')) { Remove-Item -LiteralPath (Join-Path $api 'wwwroot') -Recurse -Force }
        # ★ 必须**复制**而不是搬走：搬走会让备份目录失去前端，回滚后站点只剩 API、Web 控制台 404
        #   （2026-09-22 回滚演练实测：回滚到 Api.bak-* 后 GET / 返回 404，因为备份里没有 wwwroot）。
        #   复制后每个备份都是"可整体回滚"的完整点，代价是一次本地目录拷贝。
        Copy-Item -LiteralPath $bakWww -Destination (Join-Path $api 'wwwroot') -Recurse -Force
        W "已复制现场 wwwroot 到新目录（备份目录仍保留一份，保证回滚后前端可用）"
    }
New-Item -ItemType Directory -Path (Join-Path $api 'logs') -Force | Out-Null

Start-CenterPool
W "等待 /health …"
$deadline = (Get-Date).AddSeconds($HealthTimeoutSeconds)
$health = ''
do {
    Start-Sleep -Seconds 4
    $health = Get-Health $HealthUrl
    W "health = $health"
} while ($health -notmatch '^200' -and (Get-Date) -lt $deadline)
if ($health -notmatch '^200') {
    W "!!! /health 在 ${HealthTimeoutSeconds}s 内未恢复：$health"
    W "需保留现场并检查 IIS AspNetCore Module / Api 启动异常"
    throw "/health 在 ${HealthTimeoutSeconds}s 内未恢复：$health"
}
$backupCreated = $false

$hdr = @{ 'X-User' = 'deploy-check'; 'X-Role' = 'SystemAdmin' }
try {
    $s = Invoke-RestMethod -Uri 'http://127.0.0.1:5000/api/archive/storage-settings' -Headers $hdr -TimeoutSec 20
    W ("storage-settings: backend={0};root={1};restore={2};openUrlBase={3}" -f $s.backend, $s.storageRoot, $s.restoreUrlBase, $s.openUrlBase)
} catch { W "storage-settings 检查失败：$($_.Exception.Message)" }
try {
    $p = Invoke-WebRequest -Uri 'http://127.0.0.1:5000/api/archive/policies' -UseBasicParsing -Headers $hdr -TimeoutSec 20
    W ("policies = {0}（长度 {1}）" -f $p.StatusCode, ([string]$p.Content).Length)
} catch { W "policies 检查失败：$($_.Exception.Message)" }

W "回退方式：停池 → Remove-Item $api -Recurse -Force → Move-Item $bak $api → 起池"
W "deploy-center-api-done"
