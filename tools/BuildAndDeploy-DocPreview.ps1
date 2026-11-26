<#
.SYNOPSIS
在服务器上构建并就地升级独立预览服务（IIS 站点 DocPreview，C:\WebApps\DocPreview）。

.DESCRIPTION
预览服务是用户直接访问的组件，升级必须"可回滚 + 升级后自检"：
  1) dotnet publish（net10.0，隔离到 _build\docpreview-<时间戳>）
  2) 备份现场目录到 DocPreview.bak-<时间戳>（**不含** runtime/cache/temp/logs，避免几个 GB 的复制）
  3) **先停应用池**（in-process 托管会把 DocPreview.dll 锁住，不停就复制 → robocopy 无限重试卡死，
     实测现场踩过：日志停在"替换服务文件"，DLL 因被占用无法覆盖）
  4) robocopy 新产物 → 现场（保留现场 appsettings.json / runtime / cache / temp / logs / install-service.cmd）
  5) 启动应用池 + 轮询 /health，健康才留下；不健康**自动回滚**到备份并再自检

注意：本脚本只做"服务本体"升级；LibreOffice 运行环境（runtime/）不动。
#>
[CmdletBinding()]
param(
    [string]$Stage = 'C:\SharePointMonitoring\_src\src\DocPreview',
    [string]$InstallDir = 'C:\WebApps\DocPreview',
    [string]$OutRoot = 'C:\SharePointMonitoring\_build',
    [string]$AppPool = 'DocPreviewPool',
    [string]$HealthUrl = 'http://127.0.0.1:8080/health',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\build-deploy-docpreview.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    Write-Host $m
    try { Add-Content -LiteralPath $LogPath -Value ("[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m) -Encoding UTF8 } catch { }
}
Set-Content -LiteralPath $LogPath -Value ("# 构建部署 DocPreview " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8

$project = Join-Path $Stage 'DocPreview.csproj'
if (-not (Test-Path -LiteralPath $project)) { W ('!!! 缺少 ' + $project); exit 1 }

$out = Join-Path $OutRoot ('docpreview-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
New-Item -ItemType Directory -Path $out -Force | Out-Null
W ("dotnet publish → " + $out)
& dotnet publish $project -c Release -o $out --nologo -v m 2>&1 | ForEach-Object { W ("  " + $_) }
if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath (Join-Path $out 'DocPreview.dll'))) {
    W '!!! publish 失败或产物缺少 DocPreview.dll，**不做任何替换**'; exit 1
}

$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$bak = "$InstallDir.bak-$stamp"
New-Item -ItemType Directory -Path $bak -Force | Out-Null
W ("备份现场（不含 runtime/cache/temp/logs）→ " + $bak)
& robocopy $InstallDir $bak /E /XD runtime cache temp logs runtimes .installers /NFL /NDL /NJH /NJS /NP | Out-Null
W ("  robocopy 退出码 " + $LASTEXITCODE)

W "停止应用池（避免 in-process 托管的 DLL 被占用导致复制卡死）"
try { & "$env:SystemRoot\system32\inetsrv\appcmd.exe" stop apppool /apppool.name:$AppPool 2>&1 | ForEach-Object { W ("  " + $_) } }
catch { W ("  appcmd stop 失败：" + $_.Exception.Message) }
for ($i = 0; $i -lt 20; $i++) {
    $w3 = Get-CimInstance Win32_Process -Filter "Name='w3wp.exe'" -ErrorAction SilentlyContinue |
        Where-Object { $_.CommandLine -match $AppPool }
    if (-not $w3) { break }
    Start-Sleep -Seconds 2
}

W "替换服务文件（保留现场配置与运行环境）"
& robocopy $out $InstallDir /E /XD runtime cache temp logs /XF appsettings.json appsettings.Development.json install-service.cmd /R:2 /W:2 /NFL /NDL /NJH /NJS /NP | Out-Null
W ("  robocopy 退出码 " + $LASTEXITCODE + "（>=8 视为失败）")
if ($LASTEXITCODE -ge 8) {
    W '!!! 复制失败 → 用备份还原并启动应用池'
    & robocopy $bak $InstallDir /E /XD runtime cache temp logs /XF appsettings.json /R:2 /W:2 /NFL /NDL /NJH /NJS /NP | Out-Null
    try { & "$env:SystemRoot\system32\inetsrv\appcmd.exe" start apppool /apppool.name:$AppPool 2>&1 | Out-Null } catch { }
    W 'build-deploy-docpreview-done'
    exit 1
}

W "启动应用池"
try { & "$env:SystemRoot\system32\inetsrv\appcmd.exe" start apppool /apppool.name:$AppPool 2>&1 | ForEach-Object { W ("  " + $_) } }
catch { W ("  appcmd start 失败：" + $_.Exception.Message) }

$healthy = $false
for ($i = 0; $i -lt 30; $i++) {
    Start-Sleep -Seconds 3
    try {
        $r = Invoke-WebRequest -Uri $HealthUrl -TimeoutSec 10 -UseBasicParsing -ErrorAction Stop
        if ($r.StatusCode -eq 200) { $healthy = $true; W ("  /health OK：" + $r.Content.Substring(0, [Math]::Min(160, $r.Content.Length))); break }
    } catch { }
}

if ($healthy) {
    W '升级完成且自检通过'
} else {
    W '!!! /health 未通过 → 自动回滚'
    try { & "$env:SystemRoot\system32\inetsrv\appcmd.exe" stop apppool /apppool.name:$AppPool 2>&1 | Out-Null } catch { }
    Start-Sleep -Seconds 5
    & robocopy $bak $InstallDir /E /XD runtime cache temp logs /XF appsettings.json /R:2 /W:2 /NFL /NDL /NJH /NJS /NP | Out-Null
    try { & "$env:SystemRoot\system32\inetsrv\appcmd.exe" start apppool /apppool.name:$AppPool 2>&1 | Out-Null } catch { }
    Start-Sleep -Seconds 10
    try {
        $r2 = Invoke-WebRequest -Uri $HealthUrl -TimeoutSec 10 -UseBasicParsing -ErrorAction Stop
        W ("回滚后 /health：" + $r2.StatusCode)
    } catch { W ('回滚后 /health 仍失败：' + $_.Exception.Message) }
    W 'build-deploy-docpreview-done'
    exit 1
}
W 'build-deploy-docpreview-done'
