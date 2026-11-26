<#
.SYNOPSIS
不依赖"上次记下的 IP"，主动到局域网里把两台测试 VM（SP 农场）找出来。

.DESCRIPTION
用户约定（2026-09-23）："如果再发生变化你自己去 vm 里找，我这 2 台是虚拟机"。
所以本脚本不再要求人工提供新 IP，按下列顺序自己找：

  1) DNS：GetHostAddresses(<主机名>) —— 最快，能解析就直接用；
  2) 网段扫描：把本机所有 IPv4 /24 网段（含 VMware VMnet1/VMnet8）里 445 开放的机器列出来；
     逐个建立 SMB 会话后读**身份标记文件** <c$\SharePointMonitoring\runtime-vm-id.txt>，
     内容就是该机的计算机名 —— 名字对得上才认，避免误认成别的 Windows 机；
  3) 兜底：标记文件不在时用 nbtstat -A <ip> 解析 NetBIOS 名（慢，约 10s/台）。

找到后写入 runtime\hosts.json（Host 用主机名、Addresses 记当前所有 IPv4），
后续工具一律按主机名/此处结果访问；IP 再变只要重跑本脚本。

标记文件由 -WriteMarker 维护（默认会给目标机写一份，内容为计算机名）。

.EXAMPLE
.\Find-Vms.ps1
.\Find-Vms.ps1 -MachineNames WIN-BTK47LMFDFJ -SubnetPrefixes 192.168.202
.\Find-Vms.ps1 -NoScan              # 只走 DNS，不扫网段
#>
[CmdletBinding()]
param(
    [string[]]$MachineNames = @('WIN-0HCOS5TO4J1', 'WIN-BTK47LMFDFJ'),
    # 额外要扫的 /24 前缀（例如 192.168.202）。留空 = 自动取本机所有 IPv4 /24 网段。
    [string[]]$SubnetPrefixes = @(),
    [switch]$NoScan,
    # 跳过 DNS，强制走"扫网段 + 身份标记"这条路（用于演练"IP 变了"的真实场景）。
    [switch]$ForceScan,
    # 本地发现：先读 ARP/邻居表（默认）；-UsePortScan 才做 TCP 445 全段扫描。
    # 注意：本机装了 Clash 类代理（TUN 模式）时，**任意 IP:端口都会被代理接受**，
    # 全段端口扫描会返回几百个假"开放"主机（2026-09-23 实测 508 个地址报 481 台开放）。
    [switch]$UsePortScan,
    [int]$MaxCandidates = 60,
    [int]$ScanPort = 445,
    [int]$ConnectTimeoutMs = 200,
    [int]$Throttle = 64,
    [switch]$WriteMarker,
    [string]$MarkerRelativePath = 'SharePointMonitoring\runtime-vm-id.txt',
    [string]$User = $(if ($env:ARCHIVE_REMOTE_USER) { $env:ARCHIVE_REMOTE_USER } else { 'CONTOSO\svc-monitoring' }),
    [string]$Password = $env:ARCHIVE_REMOTE_PASSWORD,
    [string]$StatePath = (Join-Path (Split-Path -Parent $PSScriptRoot) 'runtime\hosts.json'),
    [string]$LogPath = (Join-Path (Split-Path -Parent $PSScriptRoot) 'runtime\find-vms.log')
)
$ErrorActionPreference = 'Continue'
try { New-Item -ItemType Directory -Force -Path (Split-Path -Parent $LogPath) | Out-Null } catch { }
Set-Content -LiteralPath $LogPath -Value ("# find-vms " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }

if ([string]::IsNullOrWhiteSpace($Password)) { W '缺少环境变量 ARCHIVE_REMOTE_PASSWORD（SMB 建会话需要）'; W 'find-vms-done'; exit 2 }

# —— 本机 IPv4 /24 网段（排除回环、APIPA、Clash 等虚拟网卡）——
function Get-LocalSubnetPrefixes {
    $skip = @('127.', '169.254.', '198.18.', '198.19.', '100.64.')
    $out = New-Object System.Collections.Generic.List[string]
    foreach ($a in (Get-NetIPAddress -AddressFamily IPv4 -ErrorAction SilentlyContinue)) {
        $ip = $a.IPAddress
        if (-not $ip) { continue }
        if ($skip | Where-Object { $ip.StartsWith($_) }) { continue }
        $p = ($ip -split '\.')[0..2] -join '.'
        if (-not $out.Contains($p)) { $out.Add($p) }
    }
    return $out
}

function New-SmbSession([string]$hostOrIp, [string]$user, [string]$pass) {
    $unc = "\\$hostOrIp\c$"
    try { & net use $unc /delete /y 2>&1 | Out-Null } catch { }
    try { $null = & net use $unc /user:$user $pass 2>&1 } catch { }
    return (Test-Path -LiteralPath (Join-Path $unc 'Windows'))
}

function Get-MarkerName([string]$ip, [string]$user, [string]$pass, [string]$markerRel) {
    if (-not (New-SmbSession $ip $user $pass)) { return $null }
    $p = "\\$ip\c$\$markerRel"
    try { if (Test-Path -LiteralPath $p) { return (Get-Content -LiteralPath $p -Raw).Trim() } } catch { }
    return $null
}

function Get-NetBiosName([string]$ip) {
    try {
        $txt = & nbtstat -A $ip 2>&1 | Out-String
        $m = [regex]::Match($txt, '(?m)^\s*([^\s<]+)\s*<00>\s+UNIQUE')
        if ($m.Success) { return $m.Groups[1].Value.Trim() }
    } catch { }
    return $null
}

function Test-TcpPort([string]$ip, [int]$port, [int]$timeoutMs) {
    $c = New-Object System.Net.Sockets.TcpClient
    try {
        $ar = $c.BeginConnect($ip, $port, $null, $null)
        if ($ar.AsyncWaitHandle.WaitOne($timeoutMs)) { $c.EndConnect($ar); return $true }
        return $false
    } catch { return $false } finally { $c.Close() }
}

# 上次发现的结果（含地址与网卡 MAC）：IP 会变，但**网卡 MAC 不变**，
# 所以先按 MAC 找，再按"上次地址 → DNS → 邻居表"的顺序找，命中通常在第 1-3 次尝试。
$state = @{}
if (Test-Path -LiteralPath $StatePath) {
    try { (Get-Content -LiteralPath $StatePath -Raw | ConvertFrom-Json).PSObject.Properties | ForEach-Object { $state[$_.Name] = $_.Value } } catch { }
}
$knownAddrs = New-Object System.Collections.Generic.List[string]
$knownMacs = New-Object System.Collections.Generic.List[string]
foreach ($n in $MachineNames) {
    if (-not $state.ContainsKey($n)) { continue }
    foreach ($a in @($state[$n].Addresses)) { if ($a) { $knownAddrs.Add($a) } }
    foreach ($m in @($state[$n].Macs)) { if ($m) { $knownMacs.Add(($m -replace ':', '-').ToUpperInvariant()) } }
}

$found = @{}

# —— 1. DNS ——
W '== 1. DNS 解析 =='
if ($ForceScan) { W '  （-ForceScan：跳过 DNS）' }
foreach ($name in $MachineNames) {
    if ($ForceScan) { W ("  {0} -> 跳过（-ForceScan）" -f $name); continue }
    $addrs = @()
    try {
        $addrs = @([System.Net.Dns]::GetHostAddresses($name) |
            Where-Object { $_.AddressFamily -eq [System.Net.Sockets.AddressFamily]::InterNetwork } |
            ForEach-Object { $_.IPAddressToString } |
            Where-Object { $_ -notmatch '^169\.254\.' })
    } catch { }
    # DNS 里的 A 记录可能还是"改 IP 之前的旧地址"，所以必须再用 445 探活确认，
    # 否则会把死地址当成"找到了"（现场：SP 自己会把 Web 应用地址改掉，DNS 反而最不可信）。
    $alive = @($addrs | Where-Object { Test-TcpPort $_ 445 $ConnectTimeoutMs })
    if ($alive.Count -gt 0) {
        W ("  {0} -> {1}" -f $name, ($addrs -join ', '))
        $found[$name] = @{ Addresses = $addrs; Source = 'dns' }
    } elseif ($addrs.Count -gt 0) {
        W ("  {0} -> DNS 有记录 {1} 但 445 全不通（旧地址），转网段扫描" -f $name, ($addrs -join ', '))
    } else {
        W ("  {0} -> DNS 无 A 记录" -f $name)
    }
}

# —— 2. 扫网段 ——
$pending = @($MachineNames | Where-Object { -not $found.ContainsKey($_) })
if ($pending.Count -gt 0 -and -not $NoScan) {
    $prefixes = if ($SubnetPrefixes.Count -gt 0) { @($SubnetPrefixes | ForEach-Object { $_.TrimEnd('.').TrimEnd('/') }) } else { @(Get-LocalSubnetPrefixes) }
    $targets = New-Object System.Collections.Generic.List[string]
    foreach ($p in $prefixes) { foreach ($i in 1..254) { $targets.Add("$p.$i") } }
    W ("== 2. 扫网段（{0} 个 /24，{1} 个地址，端口 {2}，超时 {3}ms）==" -f $prefixes.Count, $targets.Count, $ScanPort, $ConnectTimeoutMs)
    W ("  网段：" + ($prefixes -join ', '))
    if ($UsePortScan) {
        $scanPort = $ScanPort
        $scanTimeout = $ConnectTimeoutMs
        # 注意：-Parallel 的 runspace 里看不到本脚本定义的函数，这里把探测逻辑内联。
        $open = @($targets | ForEach-Object -Parallel {
            $c = New-Object System.Net.Sockets.TcpClient
            try {
                $ar = $c.BeginConnect($_, $using:scanPort, $null, $null)
                if ($ar.AsyncWaitHandle.WaitOne($using:scanTimeout)) { $c.EndConnect($ar); $_ }
            } catch { } finally { $c.Close() }
        } -ThrottleLimit $Throttle)
        if ($open.Count -gt ($targets.Count * 0.25)) {
            W ("  ！端口扫描返回 {0}/{1} 台，比例异常 —— 本机很可能有代理/VPN（Clash TUN）在拦截，结果不可信。" -f $open.Count, $targets.Count)
            W '  ！已忽略端口扫描结果，改用 ARP/邻居表。'
            $open = @()
        } else {
            W ("  445 开放主机 " + $open.Count + " 台：" + ($open -join ', '))
        }
    } else {
        $open = @()
    }

    # 广播 ping 唤一遍子网，让邻居表尽快补齐（不会造成假条目：只是让真实主机回 ARP）。
    foreach ($p in $prefixes) { try { & ping -n 1 -w 400 "$p.255" | Out-Null } catch { } }
    Start-Sleep -Milliseconds 800

    # ARP/邻居表：真实主机才有邻居项；Clash TUN 造的假地址不在物理网卡上。
    $neighbors = Get-NetNeighbor -AddressFamily IPv4 -ErrorAction SilentlyContinue |
        Where-Object {
            $_.LinkLayerAddress -match '^([0-9A-Fa-f]{2}-){5}[0-9A-Fa-f]{2}$' -and
            $_.LinkLayerAddress -notmatch '^(FF-FF-FF-FF-FF-FF|01-00-5E-)' -and
            $_.InterfaceAlias -notmatch 'FlClash|Loopback|蓝牙' -and
            $_.IPAddress -match '^\d+\.\d+\.\d+\.\d+$' -and
            $_.State -ne 'Unreachable'
        }
    foreach ($p in $prefixes) {
        $neighbors = @($neighbors) + @(Get-NetNeighbor -AddressFamily IPv4 -ErrorAction SilentlyContinue | Where-Object {
            $_.IPAddress -like "$p.*" -and
            $_.LinkLayerAddress -match '^([0-9A-Fa-f]{2}-){5}[0-9A-Fa-f]{2}$' -and
            $_.LinkLayerAddress -notmatch '^(FF-FF-FF-FF-FF-FF|01-00-5E-)' -and
            $_.InterfaceAlias -notmatch 'FlClash|Loopback|蓝牙' -and
            $_.State -ne 'Unreachable' })
    }
    # 优先级：① 上次地址/DNS 地址 ② 网卡 MAC 与上次一致 ③ VMware 前缀（这批测试机是 VMware 虚拟机）
    # ④ 其余邻居；同级里 Reachable 优先。
    $prioritized = @($neighbors | Sort-Object IPAddress -Unique | ForEach-Object {
        $prio = 4
        if ($knownAddrs -contains $_.IPAddress) { $prio = 0 }
        elseif ($knownMacs -contains ($_.LinkLayerAddress -replace ':', '-').ToUpperInvariant()) { $prio = 1 }
        elseif ($_.LinkLayerAddress -match '^(00-0C-29|00-50-56|00-05-69|52-54-00)') { $prio = 2 }
        [pscustomobject]@{ IP = $_.IPAddress; Mac = $_.LinkLayerAddress; Prio = $prio; State = $_.State }
    })
    $ordered = @($knownAddrs) + @($prioritized | Where-Object { $_.Prio -eq 0 } | Select-Object -ExpandProperty IP)
    $ordered += @($prioritized | Where-Object { $_.Prio -eq 1 } | Select-Object -ExpandProperty IP)
    $ordered += @($prioritized | Where-Object { $_.Prio -eq 2 } | Select-Object -ExpandProperty IP)
    $ordered += @($prioritized | Where-Object { $_.Prio -ge 3 -and $_.State -eq 'Reachable' } | Select-Object -ExpandProperty IP)
    $ordered += @($prioritized | Where-Object { $_.Prio -ge 3 -and $_.State -ne 'Reachable' } | Select-Object -ExpandProperty IP)
    $open = @(@($open) + @($ordered) | Where-Object { $_ } | Select-Object -Unique)
    W ("  候选主机 {0} 台（MAC 匹配 {1} 条 / 上次地址 {2} 条），最多尝试 {3} 台" -f $open.Count, $knownMacs.Count, $knownAddrs.Count, $MaxCandidates)

    $tried = 0
    foreach ($ip in $open) {
        if ($pending.Count -eq 0) { break }
        if ($tried -ge $MaxCandidates) { W ("  已达尝试上限 {0}，停止" -f $MaxCandidates); break }
        $tried++
        $marker = Get-MarkerName $ip $User $Password $MarkerRelativePath
        $identity = $marker
        if (-not $identity -and $UsePortScan) { $identity = Get-NetBiosName $ip }
        if (-not $identity) { W ("  {0}: 无标记文件也读不到 NetBIOS 名，跳过" -f $ip); continue }
        $match = $MachineNames | Where-Object { $_.ToLowerInvariant() -eq $identity.ToLowerInvariant() } | Select-Object -First 1
        if (-not $match) { W ("  {0}: 身份 {1} 不在目标列表，跳过" -f $ip, $identity); continue }
        W ("  {0}: 身份 {1}（{2}）命中" -f $ip, $identity, $(if ($marker) { '标记文件' } else { 'nbtstat' }))
        $mac = ($prioritized | Where-Object { $_.IP -eq $ip } | Select-Object -First 1).Mac
        $found[$match] = @{ Addresses = @($ip); Macs = @($mac); Source = $(if ($marker) { 'marker' } else { 'nbtstat' }) }
        $pending = @($MachineNames | Where-Object { -not $found.ContainsKey($_) })
    }
}

# —— 3. 汇总 + 写状态 ——
W ''
W '== 3. 结果 =='
# 记录 MAC：IP 会变，MAC 不变 —— 下次发现优先按 MAC 命中。
$macByIp = @{}
try {
    Get-NetNeighbor -AddressFamily IPv4 -ErrorAction SilentlyContinue | Where-Object {
        $_.LinkLayerAddress -match '^([0-9A-Fa-f]{2}-){5}[0-9A-Fa-f]{2}$' -and $_.LinkLayerAddress -notmatch '^(FF-FF-FF-FF-FF-FF|01-00-5E-)'
    } | ForEach-Object { if (-not $macByIp.ContainsKey($_.IPAddress)) { $macByIp[$_.IPAddress] = $_.LinkLayerAddress } }
} catch { }
$missing = @()
foreach ($name in $MachineNames) {
    if (-not $found.ContainsKey($name)) {
        $missing += $name
        W ("  {0}: 未找到" -f $name)
        continue
    }
    $addrs = @($found[$name].Addresses)
    # 端口探测用"真协议"而不是裸 TCP：本机 Clash TUN 会把任意 IP:端口都接受，
    # 裸 TCP 探测会给出假"开放"。SMB 用建会话、5985 用 WSMan 协商、80 用 HTTP 取状态码。
    $smbOk = New-SmbSession $name $User $Password
    $winrmOk = $false
    try { if (Test-WSMan -ComputerName $name -ErrorAction Stop) { $winrmOk = $true } } catch { $winrmOk = $false }
    $httpOk = $false
    $httpText = '失败'
    try {
        # 401/302 也算"站点在服务"（SharePoint 默认要 Windows 认证）。
        $r = Invoke-WebRequest -Uri ("http://" + $name + "/") -UseBasicParsing -TimeoutSec 10 -SkipHttpErrorCheck -ErrorAction Stop
        $httpText = [string][int]$r.StatusCode
        $httpOk = ([int]$r.StatusCode -lt 500)
    } catch {
        $httpOk = $false
    }
    $ports = @{ '445' = $smbOk; '5985' = $winrmOk; '80' = $httpOk }
    $reachable = $smbOk
    $macs = @()
    foreach ($ip in $addrs) { if ($macByIp.ContainsKey($ip)) { $macs += $macByIp[$ip] } }
    foreach ($m in @($found[$name].Macs)) { if ($m -and $macs -notcontains $m) { $macs += $m } }
    if ($WriteMarker -and $addrs.Count -gt 0) {
        foreach ($ip in $addrs) {
            if (New-SmbSession $ip $User $Password) {
                try { Set-Content -LiteralPath ("\\$ip\c$\$MarkerRelativePath") -Value $name -Encoding ASCII; W ("  已写标记 " + $ip) } catch { W ("  写标记失败 " + $ip) }
            }
        }
    }
    W ("  {0}: {1}（来源 {2}，SMB 可达 {3}，端口 445/5985 = {4}/{5}，HTTP / = {6}，MAC {7}）" -f
        $name, ($addrs -join ', '), $found[$name].Source, $reachable, $ports['445'], $ports['5985'], $httpText, ($macs -join ' / '))
    $state[$name] = [pscustomobject]@{
        MachineName    = $name
        Host           = $name
        Addresses      = $addrs
        Macs           = $macs
        Ports          = $ports
        ResolvedAt     = (Get-Date).ToString('o')
        User           = $User
        IdentitySource = $found[$name].Source
    }
    # 历史地址：改 IP 后要拿"旧地址"去中心库里做重指向，所以每次发现都记一笔。
    try {
        $histPath = Join-Path (Split-Path -Parent $StatePath) 'vm-host-history.json'
        $hist = @{}
        if (Test-Path -LiteralPath $histPath) {
            try { (Get-Content -LiteralPath $histPath -Raw | ConvertFrom-Json).PSObject.Properties | ForEach-Object { $hist[$_.Name] = @($_.Value) } } catch { }
        }
        $rows = @()
        if ($hist.ContainsKey($name)) { $rows = @($hist[$name] | Where-Object { $_ -and $_.ip }) }
        foreach ($ip in $addrs) {
            if (-not (@($rows) | Where-Object { $_.ip -eq $ip })) {
                $rows += [pscustomobject]@{ ip = $ip; at = (Get-Date).ToString('o') }
            }
        }
        $hist[$name] = $rows
        $hist | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $histPath -Encoding UTF8
    } catch { }
}
try {
    $state | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $StatePath -Encoding UTF8
    W ("已写入 " + $StatePath)
} catch { W ("写状态失败: " + $_.Exception.Message) }

if ($missing.Count -gt 0) { W ("未找到的机器：" + ($missing -join ', ')); W 'find-vms-done'; exit 1 }
W '全部找到'
W 'find-vms-done'
exit 0
