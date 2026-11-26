<#
.SYNOPSIS
在 SharePoint 服务器上就地构建并部署三个 Agent（监控 Agent / SQL 采集器 / 归档 Agent）。

.DESCRIPTION
本机 SDK 只有 9，Agent 分别目标 net8.0（dotnet 服务）与 net472（归档 Agent，需 SOM）。
所以构建必须在服务器上做。步骤对每个 Agent 都是：
  dotnet publish → 校验产物 → 停服务 → 备份安装目录 → robocopy /E（保留现场 appsettings*.json）
  → 起服务 → 回读状态。

归档 Agent 额外要求 -p:EnableSharePointSom=true（否则会退化成 LocalFileSharePointGateway 模拟网关）。

.EXAMPLE
.\Run-OnSharePoint.ps1 -ScriptPath .\tools\BuildAndDeploy-Agents.ps1 `
  -LogFile C:\SharePointMonitoring\tools\build-deploy-agents.log -LogDoneMarker build-deploy-agents-done
#>
[CmdletBinding()]
param(
    [string]$SrcRoot = 'C:\SharePointMonitoring\_src\src',
    [string]$OutRoot = 'C:\SharePointMonitoring\_build',
    [switch]$SkipArchiveAgent,
    [switch]$SkipSqlCollector,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\build-deploy-agents.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    Write-Host $m
    try { Add-Content -LiteralPath $LogPath -Value ("[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m) -Encoding UTF8 } catch { }
}
Set-Content -LiteralPath $LogPath -Value ("# 构建部署 Agents " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8

function Publish([string]$project, [string]$tag, [string[]]$extraArgs) {
    $out = Join-Path $OutRoot ("{0}-{1}" -f $tag, (Get-Date -Format 'yyyyMMdd-HHmmss'))
    New-Item -ItemType Directory -Path $out -Force | Out-Null
    W ("dotnet publish {0} -> {1}" -f $project, $out)
    $args = @($project, '-c', 'Release', '-o', $out, '--nologo', '-v', 'm') + $extraArgs
    & dotnet publish @args 2>&1 | ForEach-Object { W ("  " + $_) }
    W ("退出码 {0}" -f $LASTEXITCODE)
    return $out
}

function Deploy([string]$stage, [string]$install, [string]$service, [string[]]$keepFiles) {
    W ("--- 部署 {0} -> {1}（服务 {2}）" -f $stage, $install, $service)
    $ts = Get-Date -Format 'yyyyMMdd-HHmmss'
    Stop-Service -Name $service -Force -ErrorAction SilentlyContinue
    for ($i = 0; $i -lt 30; $i++) {
        $s = Get-Service -Name $service -ErrorAction SilentlyContinue
        if (-not $s -or $s.Status -eq 'Stopped') { break }
        Start-Sleep -Seconds 1
    }
    W ("服务状态：{0}" -f ((Get-Service -Name $service -ErrorAction SilentlyContinue).Status))
    Copy-Item -LiteralPath $install -Destination "$install.bak-$ts" -Recurse -Force -ErrorAction SilentlyContinue

    $keepDir = Join-Path $env:TEMP ("keep-" + $ts)
    New-Item -ItemType Directory -Path $keepDir -Force | Out-Null
    foreach ($f in $keepFiles) {
        $p = Join-Path $install $f
        if (Test-Path -LiteralPath $p) { Copy-Item -LiteralPath $p -Destination (Join-Path $keepDir $f) -Force }
    }
    $xf = @(); foreach ($f in $keepFiles) { $xf += '/XF'; $xf += $f }
    & robocopy $stage $install /E @xf /NFL /NDL /NJH /NJS /NP | Out-Null
    W ("robocopy 退出码 {0}（0-7 为成功）" -f $LASTEXITCODE)
    foreach ($f in $keepFiles) {
        $src = Join-Path $keepDir $f
        if (Test-Path -LiteralPath $src) { Copy-Item -LiteralPath $src -Destination (Join-Path $install $f) -Force }
    }
    Start-Service -Name $service -ErrorAction SilentlyContinue
    $svc = $null
    for ($i = 0; $i -lt 20; $i++) {
        Start-Sleep -Seconds 1
        $svc = Get-Service -Name $service -ErrorAction SilentlyContinue
        if ($svc -and $svc.Status -eq 'Running') { break }
    }
    W ("部署后服务状态：{0}" -f ($(if ($svc) { $svc.Status } else { 'NotFound' })))
    if (-not $svc -or $svc.Status -ne 'Running') {
        # 起不来时必须给证据：服务的可执行路径 + 该 provider 最近的事件日志，否则只看到一句 Stopped。
        $q = Get-CimInstance Win32_Service -Filter ("Name='" + $service + "'") -ErrorAction SilentlyContinue
        W ("  binPath: " + $q.PathName)
        W ("  StartName: " + $q.StartName + "  ExitCode: " + $q.ExitCode)
        W "  最近事件日志："
        Get-WinEvent -FilterHashtable @{ LogName = 'Application'; StartTime = (Get-Date).AddMinutes(-10) } -MaxEvents 200 -ErrorAction SilentlyContinue |
            Where-Object { $_.Message -match [regex]::Escape($service) -or $_.ProviderName -match 'Monitoring|Archive' } |
            Select-Object -First 5 |
            ForEach-Object { W ("    [" + $_.TimeCreated.ToString('HH:mm:ss') + "] " + (($_.Message -split "`r?`n")[0])) }
    }
}

$dll = Join-Path $SrcRoot 'Monitoring.Agent\Monitoring.Agent.csproj'
$sql = Join-Path $SrcRoot 'Monitoring.SqlCollector\Monitoring.SqlCollector.csproj'
$arc = Join-Path $SrcRoot 'Archive.Agent\Archive.Agent.csproj'

# 0) 运行时体检：现场只有 .NET 10（没有 8/9）。net8.0 发布出来的 runtimeconfig 会写 8.0.0，
#    进程启动即退出、SCM 报 7009，服务"装好了但永远起不来"（2026-09-22 实际踩过）。
W "== 运行时体检 =="
& dotnet --list-runtimes 2>&1 | Where-Object { $_ -match 'Microsoft\.NETCore\.App|Microsoft\.AspNetCore\.App' } | ForEach-Object { W ("  " + $_) }

function AssertRuntime([string]$stage, [string]$dllName) {
    $rc = Join-Path $stage ([System.IO.Path]::ChangeExtension($dllName, '.runtimeconfig.json'))
    if (-not (Test-Path -LiteralPath $rc)) { W ("!!! 缺少 runtimeconfig: " + $rc); return $false }
    $json = Get-Content -LiteralPath $rc -Raw | ConvertFrom-Json
    if ($json.runtimeOptions.includedFrameworks) {
        W ("  " + $dllName + " 自包含发布（自带运行时），无需现场安装")
        return $true
    }
    $need = $json.runtimeOptions.framework.version
    $major = [int]($need -split '\.')[0]
    $found = @(& dotnet --list-runtimes 2>&1 | Where-Object { $_ -match "Microsoft\.NETCore\.App $major\." })
    if ($found.Count -eq 0) {
        W ("!!! " + $dllName + " 需要 .NET " + $need + "，现场没有 " + $major + ".x 运行时 —— 部署后服务必然起不来，已跳过替换")
        return $false
    }
    W ("  " + $dllName + " 需要 .NET " + $need + " -> 现场匹配：" + ($found[0].Trim()))
    return $true
}

function SmokeRun([string]$stage, [string]$dllName, [string]$installDir, [int]$seconds = 12) {
    if (-not (Test-Path -LiteralPath (Join-Path $stage $dllName))) { return $false }
    # 必须用**现场配置**冒烟：发布包里的 appsettings.json 是模板（连接串/token 都是空），
    # 直接跑会因为 "IngestTransport=SqlStoredProcedure 时需提供 SqlConnectionString" 之类的
    # 启动校验失败而退出，得到假阴性（2026-09-22 实测）。
    $sandbox = Join-Path $env:TEMP ("smoke-dir-" + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $sandbox -Force | Out-Null
    & robocopy $stage $sandbox /E /XF 'appsettings.json' 'appsettings.Development.json' /NFL /NDL /NJH /NJS /NP | Out-Null
    foreach ($f in @('appsettings.json', 'appsettings.Development.json')) {
        $src = Join-Path $installDir $f
        if (Test-Path -LiteralPath $src) { Copy-Item -LiteralPath $src -Destination (Join-Path $sandbox $f) -Force }
    }
    $dll = Join-Path $sandbox $dllName
    W ("  冒烟启动 " + $dll + "（现场配置 + 前台 " + $seconds + " 秒，确认能真正起来再替换服务文件）")
    $keepOut = Join-Path 'C:\SharePointMonitoring\tools' ("smoke-" + ([System.IO.Path]::GetFileNameWithoutExtension($dllName)) + ".out.txt")
    $keepErr = Join-Path 'C:\SharePointMonitoring\tools' ("smoke-" + ([System.IO.Path]::GetFileNameWithoutExtension($dllName)) + ".err.txt")
    $o = Join-Path $env:TEMP ("smoke-" + [guid]::NewGuid().ToString('N') + ".out")
    $e = Join-Path $env:TEMP ("smoke-" + [guid]::NewGuid().ToString('N') + ".err")
    $p = Start-Process -FilePath 'dotnet' -ArgumentList @($dll) -RedirectStandardOutput $o -RedirectStandardError $e -PassThru -WindowStyle Hidden
    Start-Sleep -Seconds $seconds
    $alive = -not $p.HasExited
    if ($alive) { try { Stop-Process -Id $p.Id -Force } catch { } }
    Start-Sleep -Seconds 2
    $ok = $alive
    if ($ok) { W ("    结果：进程存活 {0} 秒（启动成功）" -f $seconds) }
    else {
        W "    结果：进程已退出 —— 启动失败，放弃替换，服务保持旧版本"
        if (Test-Path -LiteralPath $e) { Get-Content -LiteralPath $e -ErrorAction SilentlyContinue | Select-Object -First 10 | ForEach-Object { W ("      stderr: " + $_) } }
        if (Test-Path -LiteralPath $o) { Get-Content -LiteralPath $o -ErrorAction SilentlyContinue | Select-Object -First 40 | ForEach-Object { W ("      stdout: " + $_) } }
    }
    # 原始输出留档，便于事后看"到底停在哪一步 / 为什么退出"
    try { if (Test-Path -LiteralPath $o) { Copy-Item -LiteralPath $o -Destination $keepOut -Force } ; if (Test-Path -LiteralPath $e) { Copy-Item -LiteralPath $e -Destination $keepErr -Force } } catch { }
    try { Remove-Item -LiteralPath $o, $e -Force -ErrorAction SilentlyContinue } catch { }
    try { Remove-Item -LiteralPath $sandbox -Recurse -Force -ErrorAction SilentlyContinue } catch { }
    return $ok
}

# 1) 监控 Agent
$stage = Publish $dll 'agent' @()
if (-not (Test-Path -LiteralPath (Join-Path $stage 'Monitoring.Agent.dll'))) { W "!!! 监控 Agent 发布缺少 DLL" }
elseif (-not (AssertRuntime $stage 'Monitoring.Agent.dll')) { W "!!! 运行时缺失，跳过监控 Agent 部署" }
elseif (-not (SmokeRun $stage 'Monitoring.Agent.dll' 'C:\SharePointMonitoring\Agent')) { W "!!! 冒烟启动失败，跳过监控 Agent 部署" }
else { Deploy $stage 'C:\SharePointMonitoring\Agent' 'SharePointMonitoring.Agent' @('appsettings.json', 'appsettings.Development.json') }

# 2) SQL 采集器（某些 WFE 节点没有这个服务，可通过 -SkipSqlCollector 跳过）
if ($SkipSqlCollector) {
    W "== 按参数跳过 SQL 采集器部署 =="
} else {
    $stage2 = Publish $sql 'sqlcollector' @()
    if (-not (Test-Path -LiteralPath (Join-Path $stage2 'Monitoring.SqlCollector.dll'))) { W "!!! SQL 采集器发布缺少 DLL" }
    elseif (-not (AssertRuntime $stage2 'Monitoring.SqlCollector.dll')) { W "!!! 运行时缺失，跳过 SQL 采集器部署" }
    elseif (-not (SmokeRun $stage2 'Monitoring.SqlCollector.dll' 'C:\SharePointMonitoring\SqlCollector')) { W "!!! 冒烟启动失败，跳过 SQL 采集器部署" }
    else { Deploy $stage2 'C:\SharePointMonitoring\SqlCollector' 'SharePointMonitoring.SqlCollector' @('appsettings.json', 'appsettings.Development.json') }
}

# 3) 归档 Agent（SOM）
if (-not $SkipArchiveAgent) {
    $stage3 = Publish $arc 'archive-agent-som' @('-p:EnableSharePointSom=true')
    $exe = Join-Path $stage3 'Archive.Agent.exe'
    if (-not (Test-Path -LiteralPath $exe)) { W "!!! 归档 Agent 发布缺少 exe" }
    else {
        $bytes = [System.IO.File]::ReadAllBytes($exe)
        $text = [System.Text.Encoding]::ASCII.GetString($bytes)
        W ("SOM 自检（exe 是否引用 Microsoft.SharePoint / SomSharePointGateway）：{0}" -f ($text -match 'Microsoft\.SharePoint' -or $text -match 'SomSharePointGateway'))
        & 'C:\SharePointMonitoring\tools\Deploy-ArchiveAgent.ps1' -StageDir $stage3 -ObserveSeconds 20
    }
}

W ""
W "== 部署后服务状态 =="
foreach ($n in @('SharePointMonitoring.Agent', 'SharePointMonitoring.SqlCollector', 'SharePointArchiveAgent')) {
    $s = Get-Service -Name $n -ErrorAction SilentlyContinue
    if ($s) { W ("{0,-34} {1}" -f $s.Name, $s.Status) }
}

W ""
W "== 各 Agent 日志尾部 =="
foreach ($p in @('C:\ProgramData\SharePointMonitoring\Agent\logs', 'C:\SharePointMonitoring\SqlCollector\logs', 'C:\SharePointMonitoring\ArchiveAgent\logs')) {
    if (-not (Test-Path -LiteralPath $p)) { continue }
    $f = Get-ChildItem -LiteralPath $p -File -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if (-not $f) { continue }
    W ("--- " + $f.FullName)
    Get-Content -LiteralPath $f.FullName -Tail 6 -Encoding UTF8 -ErrorAction SilentlyContinue | ForEach-Object { W ("    " + $_) }
}
W "build-deploy-agents-done"
