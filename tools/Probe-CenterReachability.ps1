<#
.SYNOPSIS
从当前机器探测"能否用**主机名**（而不是 IP）访问中心 API / 预览服务"——决定配置里该写名字还是 IP。

.DESCRIPTION
背景（2026-09-23）：SP2019 农场的 web.config 与 Agent 配置里，中心/预览地址写的是 **IP**
（`http://192.0.2.3:5000` / `http://192.0.2.3:8080`）。IP 一漂移就得手工改一堆地方。
本脚本逐个候选（主机名 / IP / FQDN）做三件事，给出"能不能换成名字"的确凿依据：
  1) 名称解析（[System.Net.Dns]::GetHostAddresses）；
  2) TCP 连通（5000 / 8080）；
  3) HTTP 探活（/health）。

.EXAMPLE
.\tools\Run-OnSharePoint.ps1 -ScriptPath tools\Probe-CenterReachability.ps1 `
  -ScriptArguments '-Candidates "win-0hcos5to4j1","WIN-0HCOS5TO4J1.insight.com","192.0.2.3" -LogPath C:\SharePointMonitoring\tools\probe-center.log' `
  -RemoteHost WIN-BTK47LMFDFJ -LogFile C:\SharePointMonitoring\tools\probe-center.log -LogDoneMarker probe-center-done
#>
[CmdletBinding()]
param(
    [string[]]$Candidates = @('win-0hcos5to4j1', 'WIN-0HCOS5TO4J1.insight.com', '192.0.2.3'),
    # 端口用**字符串**接收：`-Ports 5000,8080` 经 Run-OnSharePoint + powershell -File 之后会是一整串，
    # 而 [int[]] 绑定 "5000,8080" 会把它当千分位数字 → 变成 50008080（实测踩到）
    [string]$Ports = '5000,8080',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\probe-center.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# 中心可达性探测 " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8
W ("本机 = " + $env:COMPUTERNAME)

# 传参兜底：`-Candidates "a","b","c"` 经 Run-OnSharePoint（按空格拆分）+ powershell -File 之后
# 会变成**一个含逗号的字符串**（同归档 Agent 的站点列表坑），这里统一拆开。
$Candidates = @(foreach ($c in $Candidates) { foreach ($p in ([string]$c -split '[,;]')) { $v = $p.Trim().Trim('"'); if ($v) { $v } } })
$PortList = @(foreach ($p in ([string]$Ports -split '[,;]')) { $v = $p.Trim(); if ($v -match '^\d{2,5}$') { [int]$v } })
if ($Candidates.Count -eq 0) { W '!!! 没有候选地址'; W 'probe-center-done'; exit 2 }
if ($PortList.Count -eq 0) { $PortList = @(5000, 8080) }
W ("候选: " + ($Candidates -join ', ') + "   端口: " + ($PortList -join ', '))

function Test-Tcp([string]$h, [int]$port) {
    $c = New-Object System.Net.Sockets.TcpClient
    try {
        $a = $c.BeginConnect($h, $port, $null, $null)
        if (-not $a.AsyncWaitHandle.WaitOne(2500)) { return $false }
        $c.EndConnect($a); return $c.Connected
    } catch { return $false } finally { $c.Close() }
}

foreach ($cand in $Candidates) {
    W ''
    W ("== 候选 " + $cand + " ==")
    try {
        $addrs = @([System.Net.Dns]::GetHostAddresses($cand) | Where-Object { $_.AddressFamily -eq 'InterNetwork' } | ForEach-Object { $_.IPAddressToString })
        W ("  DNS 解析: " + $(if ($addrs.Count -gt 0) { $addrs -join ', ' } else { '(无 A 记录)' }))
    } catch { W ("  DNS 解析失败: " + $_.Exception.Message) }
    foreach ($p in $PortList) { W ("  TCP {0}: {1}" -f $p, (Test-Tcp $cand $p)) }
    foreach ($p in $PortList) {
        try {
            $u = "http://$cand`:$p/health"
            $r = Invoke-WebRequest -Uri $u -UseBasicParsing -TimeoutSec 10
            W ("  HTTP {0} -> {1} {2}" -f $u, $r.StatusCode, ($r.Content -replace '\s+', ' ').Substring(0, [Math]::Min(80, ($r.Content -replace '\s+', ' ').Length)))
        } catch { W ("  HTTP http://$cand`:$p/health -> " + $_.Exception.Message) }
    }
}
W 'probe-center-done'
