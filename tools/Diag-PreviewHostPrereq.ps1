<#
.SYNOPSIS
侦察"独立预览服务"宿主的运行时前置条件（只读，不改任何配置）。

.DESCRIPTION
回答三个问题：
  1) 目标机到底有没有 Node / .NET 运行时？装没装 IIS 的 ARR/URL Rewrite/ANCM？
  2) 老格式转换要用的 LibreOffice 在不在？
  3) 计划用的端口（默认 5188/8099）是否空闲、磁盘是否够。

.NOTES
只读侦察：不安装、不写配置、不改站点。用 tools/Run-OnSharePoint.ps1 投送执行。
#>
[CmdletBinding()]
param(
    [int[]]$Ports = @(5188, 8099, 8088, 5000),
    [string]$LogFile = 'C:\SharePointMonitoring\tools\Diag-PreviewHostPrereq.log'
)

$ErrorActionPreference = 'Continue'
$lines = New-Object System.Collections.Generic.List[string]
function Add-Line([string]$text) { $lines.Add($text) | Out-Null; Write-Host $text }

Add-Line "=== 预览服务宿主前置条件 === $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss') ==="
Add-Line ("主机: {0}  OS: {1}" -f $env:COMPUTERNAME, (Get-CimInstance Win32_OperatingSystem).Caption)

# --- .NET ---
Add-Line ""
Add-Line "--- .NET ---"
$dotnet = (Get-Command dotnet -ErrorAction SilentlyContinue).Source
Add-Line ("dotnet.exe: {0}" -f ($(if ($dotnet) { $dotnet } else { '未找到' })))
if ($dotnet) {
    Add-Line ("  version: {0}" -f ((& dotnet --version) 2>&1 | Out-String).Trim())
    $rt = (& dotnet --list-runtimes) 2>&1
    foreach ($r in $rt) { if ($r -match 'Microsoft\.(NETCore|AspNetCore)\.App') { Add-Line "  $r" } }
    $sdks = (& dotnet --list-sdks) 2>&1
    Add-Line ("  sdks: {0}" -f (($sdks -join '; ') -replace '^\s*$', '(无 SDK，只有运行时)'))
}
$ancm = Get-ChildItem 'C:\Program Files\IIS\Asp.Net Core Module' -ErrorAction SilentlyContinue |
    Where-Object { $_.Name -like '*.dll' } | Select-Object -ExpandProperty Name
Add-Line ("ANCM(AspNetCoreModule): {0}" -f ($(if ($ancm) { ($ancm -join ', ') } else { '未安装 → IIS 直接托管需要装一次 Hosting Bundle' })))

# --- Node ---
Add-Line ""
Add-Line "--- Node.js ---"
$node = (Get-Command node -ErrorAction SilentlyContinue).Source
if ($node) {
    Add-Line ("node.exe: {0}  version: {1}" -f $node, ((& node -v) 2>&1 | Out-String).Trim())
    $npm = (Get-Command npm -ErrorAction SilentlyContinue).Source
    Add-Line ("npm: {0}" -f ($(if ($npm) { $npm } else { '未找到' })))
} else {
    Add-Line "node.exe: 未找到（走 Node 路线需先装 Node 运行时）"
}

# --- LibreOffice（老格式转换用） ---
Add-Line ""
Add-Line "--- LibreOffice ---"
$soffice = @('C:\Program Files\LibreOffice\program\soffice.exe',
             'C:\Program Files (x86)\LibreOffice\program\soffice.exe') |
    Where-Object { Test-Path -LiteralPath $_ }
Add-Line ("soffice.exe: {0}" -f ($(if ($soffice) { $soffice -join '; ' } else { '未安装' })))

# --- IIS 能力 ---
Add-Line ""
Add-Line "--- IIS ---"
$w3 = Get-Service W3SVC -ErrorAction SilentlyContinue
Add-Line ("W3SVC: {0}" -f ($(if ($w3) { $w3.Status } else { '未安装' })))
$feat = Get-WindowsOptionalFeature -Online -ErrorAction SilentlyContinue |
    Where-Object { $_.FeatureName -like 'IIS-*' -and $_.State -eq 'Enabled' } |
    Select-Object -ExpandProperty FeatureName
foreach ($f in ($feat | Where-Object { $_ -match 'WebSocket|AspNet|StaticContent|WindowsAuth|ManagementConsole|DefaultDocument|HttpRedirect' })) { Add-Line "  $f" }
foreach ($mod in @('Application Request Routing', 'URL Rewrite')) {
    $found = Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\IIS Extensions\*' -ErrorAction SilentlyContinue |
        Where-Object { $_.PSChildName -like "*$mod*" }
    Add-Line ("  {0}: {1}" -f $mod, ($(if ($found) { '已安装' } else { '未安装' })))
}

# --- 端口与磁盘 ---
Add-Line ""
Add-Line "--- 端口 ---"
foreach ($p in $Ports) {
    $busy = Get-NetTCPConnection -LocalPort $p -State Listen -ErrorAction SilentlyContinue
    Add-Line ("  {0}: {1}" -f $p, ($(if ($busy) { "占用 PID=$($busy.OwningProcess -join ',')" } else { '空闲' })))
}
Add-Line ""
Add-Line "--- 磁盘 ---"
foreach ($d in Get-PSDrive -PSProvider FileSystem | Where-Object { $_.Used -or $_.Free }) {
    Add-Line ("  {0}: 可用 {1:N1} GB / 共 {2:N1} GB" -f $d.Name, ($d.Free / 1GB), (($d.Used + $d.Free) / 1GB))
}

$lines | Set-Content -LiteralPath $LogFile -Encoding UTF8
Add-Line ""
Add-Line "日志: $LogFile"
Write-Host 'done'
