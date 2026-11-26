<#
.SYNOPSIS
停用旧版 DocPreview Windows 服务（Kestrel/5188），只保留 IIS 站点（8080）作为唯一入口。

.DESCRIPTION
现场事实（2026-09-22，192.0.2.3）：
  - IIS 站点 DocPreview（*:8080，pool=DocPreviewPool）= 正式入口；
  - Windows 服务 DocPreview（C:\WebApps\DocPreview\DocPreview.exe，监听 5188）= 早期 Kestrel 版本残留。
三处配置（两台农场 WFE 的 ArchiveOnlineOpen:DocPreviewBaseUrl/WopiViewerUrlSrc + 中心 API 的
Archive:DocPreview:BaseUrl）**全部指向 8080**，没有任何地方引用 5188。

留着它的坏处：同一应用的第二个实例常驻（约 50MB + 自带 512MB 的 lo-runtime.zip），
排障时"到底哪个 DocPreview 在服务"会混淆；重启后自动起来更乱。

本脚本：确认无引用 → 停止服务 → 设为 Disabled → 回读状态；并给出回滚命令。

.EXAMPLE
.\Run-OnSharePoint.ps1 -ScriptPath .\tools\Retire-LegacyDocPreviewService.ps1 -LogFile C:\SharePointMonitoring\tools\retire-legacy-docpreview.log -LogDoneMarker retire-legacy-docpreview-done
#>
[CmdletBinding()]
param(
    [string]$ServiceName = 'DocPreview',
    [int]$LegacyPort = 5188,
    [int]$ProductionPort = 8080,
    [string[]]$ConfigPathsToCheck = @(
        'C:\inetpub\wwwroot\wss\VirtualDirectories\80\web.config',
        'C:\SharePointMonitoring\Api\appsettings.json'
    ),
    [switch]$SkipReferenceCheck,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\retire-legacy-docpreview.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# 停用旧版 DocPreview " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8

$svc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if (-not $svc) { W ("服务不存在 " + $ServiceName); W "retire-legacy-docpreview-done"; exit 0 }
$q = Get-CimInstance Win32_Service -Filter ("Name='" + $ServiceName + "'")
W ("当前：{0} 状态={1} 启动={2} PID={3} binPath={4}" -f $svc.Name, $svc.Status, $svc.StartType, $q.ProcessId, $q.PathName)

W ""
W ("== 引用检查：配置里是否还在用 {0} 端口 ==" -f $LegacyPort)
$referenced = $false
foreach ($p in $ConfigPathsToCheck) {
    if (-not (Test-Path -LiteralPath $p)) { W ("  （跳过，不存在）" + $p); continue }
    $hits = Select-String -Path $p -Pattern ([string]$LegacyPort) -ErrorAction SilentlyContinue
    if ($hits) { $referenced = $true; foreach ($h in $hits) { W ("  命中: {0} -> {1}" -f $p, $h.Line.Trim()) } }
    else { W ("  未引用: " + $p) }
}
if ($referenced -and -not $SkipReferenceCheck) {
    W "!!! 仍有配置引用旧端口，拒绝停用（确认无误可加 -SkipReferenceCheck 强制）"
    W "retire-legacy-docpreview-done"
    exit 2
}

W ""
W ("== 确认正式入口 {0} 可用 ==" -f $ProductionPort)
$ok = $false
try {
    $r = Invoke-WebRequest ("http://127.0.0.1:$ProductionPort/health") -UseBasicParsing -TimeoutSec 8
    $ok = ($r.StatusCode -eq 200)
    W ("  /health -> {0}" -f $r.StatusCode)
} catch { W ("  /health 失败: " + $_.Exception.Message) }
if (-not $ok) { W "!!! 正式入口不健康，拒绝停用旧服务（避免把预览彻底停掉）"; W "retire-legacy-docpreview-done"; exit 3 }

W ""
W "== 停止并禁用旧服务 =="
Stop-Service -Name $ServiceName -Force -ErrorAction SilentlyContinue
Start-Sleep -Seconds 3
W ("  停止后状态: " + (Get-Service -Name $ServiceName -ErrorAction SilentlyContinue).Status)
& sc.exe config $ServiceName start= disabled | ForEach-Object { W ("  sc> " + $_.Trim()) }
Start-Sleep -Seconds 1
$after = Get-CimInstance Win32_Service -Filter ("Name='" + $ServiceName + "'")
W ("  最终：状态={0} 启动={1}" -f (Get-Service -Name $ServiceName).Status, $after.StartMode)
W ""
W "回滚：sc config $ServiceName start= auto ; sc start $ServiceName"
W ("正式入口仍是 IIS 站点 8080；旧实例若需临时启用会占用 {0} 端口。" -f $LegacyPort)
W "retire-legacy-docpreview-done"
