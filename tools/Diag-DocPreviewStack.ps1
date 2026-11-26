<#
.SYNOPSIS
核对 DocPreview 预览服务的部署形态：8080 到底是谁在听、Windows 服务与 IIS 站点是否重复。

.DESCRIPTION
现场出现过两个东西都叫 DocPreview：一个 Windows 服务（C:\WebApps\DocPreview\DocPreview.exe）
和一个 IIS 站点/应用池。如果是同一份应用的双实例，会抢端口、也会让"预览挂了"难以定位。
本脚本只读：查监听者、服务、IIS 站点/应用池、以及 /health。
#>
[CmdletBinding()]
param(
    [int]$Port = 8080,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\diag-docpreview.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# DocPreview 部署形态核对 " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8

W ("== {0} 端口监听者 ==" -f $Port)
$conns = Get-NetTCPConnection -LocalPort $Port -State Listen -ErrorAction SilentlyContinue
if (-not $conns) { W "  （没有监听）" }
foreach ($x in $conns) {
    $p = Get-Process -Id $x.OwningProcess -ErrorAction SilentlyContinue
    W ("  PID={0} 进程={1} 路径={2}" -f $x.OwningProcess, $p.ProcessName, $p.Path)
    if ($p) { W ("    启动于 {0}  命令行: {1}" -f $p.StartTime, ((Get-CimInstance Win32_Process -Filter ("ProcessId=" + $p.Id)).CommandLine)) }
}

W ""
W "== DocPreview 相关 Windows 服务 =="
$svcs = Get-Service | Where-Object { $_.Name -match 'DocPreview|Preview' }
if (-not $svcs) { W "  （无）" }
foreach ($s in $svcs) {
    $q = Get-CimInstance Win32_Service -Filter ("Name='" + $s.Name + "'") -ErrorAction SilentlyContinue
    W ("  {0} 状态={1} 启动={2} PID={3} binPath={4}" -f $s.Name, $s.Status, $s.StartType, $q.ProcessId, $q.PathName)
}

W ""
W "== IIS 站点 / 应用池 =="
Import-Module WebAdministration -ErrorAction SilentlyContinue
$sites = Get-Website -ErrorAction SilentlyContinue | Where-Object { $_.Name -match 'DocPreview|Preview|SharePointMonitoring|SharePoint' }
if (-not $sites) { W "  （没有匹配站点）" }
foreach ($s in $sites) {
    $bindings = @($s.bindings.Collection | ForEach-Object { $_.bindingInformation }) -join ' , '
    W ("  site={0} 状态={1} appPool={2} 绑定={3} 物理路径={4}" -f $s.Name, $s.State, $s.applicationPool, $bindings, $s.physicalPath)
}
$pools = Get-WebAppPoolState -ErrorAction SilentlyContinue | Where-Object { $_.Name -match 'DocPreview|MonitoringCenter' }
foreach ($p in $pools) { W ("  pool={0} 状态={1}" -f $p.Name, $p.Value) }

W ""
W "== 预览服务自检 =="
foreach ($u in @("http://127.0.0.1:$Port/health", "http://127.0.0.1:$Port/")) {
    try {
        $r = Invoke-WebRequest $u -UseBasicParsing -TimeoutSec 8
        W ("  {0} -> {1} {2}" -f $u, $r.StatusCode, (($r.Content -replace "`r?`n", ' ').Substring(0, [Math]::Min(120, $r.Content.Length))))
    } catch { W ("  {0} 失败: {1}" -f $u, $_.Exception.Message) }
}

W ""
W "== 中心下发的预览地址配置（OnlineOpen 模块用）=="
$wc = 'C:\inetpub\wwwroot\wss\VirtualDirectories\80\web.config'
if (Test-Path -LiteralPath $wc) {
    Select-String -Path $wc -Pattern 'ArchiveOnlineOpen:(DocPreviewBaseUrl|WopiViewerUrlSrc|SitePaths)' | ForEach-Object { W ("  " + $_.Line.Trim()) }
} else { W ("  找不到 " + $wc) }
W "diag-docpreview-done"
