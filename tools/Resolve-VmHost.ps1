<#
.SYNOPSIS
自己找出虚拟机当前地址并建立 SMB 凭据（这些测试机是 VM，IP 会变）。

.DESCRIPTION
背景（2026-09-22）：第二台 SP 服务器是 VM，IP 由 192.0.2.1 变成 192.0.2.4，
于是所有按 IP 写死的工具全部"路径不存在 / Access denied"。约定：**用主机名而不是 IP**，
IP 变了就重新解析。本脚本：
  1) 优先用主机名做 DNS 解析（A 记录 → IPv4）；解析不到再按 -SubnetScan 扫 445 端口找候选；
  2) 用 -User/-Password（默认取 $env:ARCHIVE_REMOTE_PASSWORD）建立 \\<host>\c$ 的 SMB 会话；
  3) 逐个探测 445/5985/80，返回"可用的主机字符串"（优先主机名），并把结果写到 runtime\hosts.json。

以后所有工具用 -RemoteHost (Get-Content runtime\hosts.json).<name> 或直接传主机名。

.EXAMPLE
$h = .\Resolve-VmHost.ps1 -MachineName WIN-BTK47LMFDFJ
.\Run-OnSharePoint.ps1 -ScriptPath .\tools\Diag-Agents.ps1 -RemoteHost $h.Host
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$MachineName,
    [string]$User = $(if ($env:ARCHIVE_REMOTE_USER) { $env:ARCHIVE_REMOTE_USER } else { 'CONTOSO\svc-monitoring' }),
    [string]$Password = $env:ARCHIVE_REMOTE_PASSWORD,
    [string[]]$SubnetScan = @(),
    [string]$StatePath = (Join-Path (Split-Path -Parent $PSScriptRoot) 'runtime\hosts.json'),
    [string]$LogPath = (Join-Path (Split-Path -Parent $PSScriptRoot) 'runtime\resolve-vmhost.log')
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
try { New-Item -ItemType Directory -Force -Path (Split-Path -Parent $LogPath) | Out-Null } catch { }
Set-Content -LiteralPath $LogPath -Value ("# resolve vm host " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " name=" + $MachineName) -Encoding UTF8

$candidates = New-Object System.Collections.Generic.List[string]

W "== 1. DNS =="
try {
    foreach ($ip in [System.Net.Dns]::GetHostAddresses($MachineName)) {
        if ($ip.AddressFamily -eq [System.Net.Sockets.AddressFamily]::InterNetwork) {
            W ("  {0} -> {1}" -f $MachineName, $ip.IPAddressToString)
            if (-not $candidates.Contains($ip.IPAddressToString)) { $candidates.Add($ip.IPAddressToString) }
        }
    }
} catch { W ("  DNS 解析失败: " + $_.Exception.Message) }
if ($candidates.Count -eq 0) { W "  （没有 A 记录，稍后按 -SubnetScan 扫）" }

if ($candidates.Count -eq 0 -and $SubnetScan.Count -gt 0) {
    W "== 1b. 扫网段找 445 =="
    foreach ($prefix in $SubnetScan) {
        foreach ($i in 1..254) {
            $ip = "$prefix.$i"
            $t = New-Object System.Net.Sockets.TcpClient
            try {
                $ar = $t.BeginConnect($ip, 445, $null, $null)
                if ($ar.AsyncWaitHandle.WaitOne(250)) { $t.EndConnect($ar); if (-not $candidates.Contains($ip)) { $candidates.Add($ip); W ("  " + $ip + " 445 开放") } }
            } catch { } finally { $t.Close() }
        }
    }
}

W ""
W "== 2. 建立 SMB 凭据并验证 =="
$working = $null
foreach ($h in (@($MachineName) + $candidates)) {
    foreach ($shareHost in @($h)) {
        $unc = "\\$shareHost\c$"
        try {
            & net use $unc /delete 2>&1 | Out-Null
            $out = & net use $unc /user:$User $Password 2>&1
            if (Test-Path (Join-Path $unc 'Windows')) { W ("  {0}: 可访问（{1}）" -f $shareHost, ($out | Select-Object -First 1)); $working = $shareHost; break }
            W ("  {0}: net use 返回 [{1}] 但路径不可访问" -f $shareHost, (($out | Select-Object -First 1)))
        } catch { W ("  {0}: " + $_.Exception.Message) }
    }
    if ($working) { break }
}

W ""
W "== 3. 端口探测（445/5985/80）=="
$ports = @{}
foreach ($p in @(445, 5985, 80)) {
    try {
        $r = Test-NetConnection -ComputerName ($working ?? $MachineName) -Port $p -WarningAction SilentlyContinue
        $ports["$p"] = $r.TcpTestSucceeded
    } catch { $ports["$p"] = $false }
    W ("  port {0} -> {1}" -f $p, $ports["$p"])
}

$result = [pscustomobject]@{
    MachineName = $MachineName
    Host        = $working
    Addresses   = @($candidates)
    Ports       = $ports
    ResolvedAt  = (Get-Date).ToString('o')
    User        = $User
}
try {
    $state = @{}
    if (Test-Path -LiteralPath $StatePath) {
        $existing = Get-Content -LiteralPath $StatePath -Raw | ConvertFrom-Json
        foreach ($p in $existing.PSObject.Properties) { $state[$p.Name] = $p.Value }
    }
    $state[$MachineName] = $result
    $state | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $StatePath -Encoding UTF8
    W ("已写入状态文件 " + $StatePath)
} catch { W ("写状态文件失败: " + $_.Exception.Message) }

W ""
if ($working) { W ("结论: 可用主机 = " + $working) } else { W "结论: 未找到可用主机（检查 VM 是否开机/凭据/防火墙）" }
W "resolve-vmhost-done"
$result
