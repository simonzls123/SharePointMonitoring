<#
.SYNOPSIS
一次把两台测试 VM（SP 农场）找出来：解析主机名 → 探端口 → 建 SMB 会话 → 打印可用地址。

.DESCRIPTION
背景：这两台是虚拟机，IP 会变（实测 WIN-BTK47LMFDFJ: 192.0.2.1 → 192.0.2.4）。
所有工具都按**主机名**工作，地址变了只要重跑本脚本即可（结果写 runtime\hosts.json）。

默认机器（可用 -MachineNames 覆盖）：
  WIN-0HCOS5TO4J1   第一台（SP2016，中心 API/预览服务/归档 Agent 都在这）
  WIN-BTK47LMFDFJ   第二台（SP2019，IP 变过）

.EXAMPLE
.\Resolve-Vms.ps1
.\Resolve-Vms.ps1 -MachineNames WIN-BTK47LMFDFJ -SubnetScan 192.168.202
#>
[CmdletBinding()]
param(
    [string[]]$MachineNames = @('WIN-0HCOS5TO4J1', 'WIN-BTK47LMFDFJ'),
    [string[]]$SubnetScan = @(),
    [string]$User = $(if ($env:ARCHIVE_REMOTE_USER) { $env:ARCHIVE_REMOTE_USER } else { 'CONTOSO\svc-monitoring' }),
    [string]$Password = $env:ARCHIVE_REMOTE_PASSWORD
)
$ErrorActionPreference = 'Continue'
$root = Split-Path -Parent $PSScriptRoot
$statePath = Join-Path $root 'runtime\hosts.json'

$state = @{}
if (Test-Path -LiteralPath $statePath) {
    try { (Get-Content -LiteralPath $statePath -Raw | ConvertFrom-Json).PSObject.Properties | ForEach-Object { $state[$_.Name] = $_.Value } } catch { }
}

foreach ($name in $MachineNames) {
    Write-Host ("=== " + $name + " ===")
    try { $h = & (Join-Path $PSScriptRoot 'Resolve-VmHost.ps1') -MachineName $name -User $User -Password $Password -SubnetScan $SubnetScan -StatePath $statePath -LogPath (Join-Path $root 'runtime\resolve-vmhost.log') } catch { Write-Host ("  解析失败：" + $_.Exception.Message); continue }
    if (-not $h) { continue }
    $addrs = @($h.Addresses)
    if ($addrs.Count -eq 0) {
        try {
            $addrs = @([System.Net.Dns]::GetHostEntry($h.Host).AddressList |
                Where-Object { $_.AddressFamily -eq [System.Net.Sockets.AddressFamily]::InterNetwork } |
                ForEach-Object { $_.IPAddressToString })
        } catch { }
        if ($addrs.Count -eq 0) {
            try {
                $ping = Test-Connection -TargetName $h.Host -Count 1 -ErrorAction Stop
                $addrs = @($ping | ForEach-Object {
                    if ($_.Address) { $_.Address }
                    elseif ($_.IPV4Address) { $_.IPV4Address.IPAddressToString }
                } | Where-Object { $_ })
            } catch { }
        }
        $v4 = @($addrs | Where-Object { $_ -match '^\d+\.\d+\.\d+\.\d+$' })
        if ($v4.Count -gt 0) { $addrs = $v4 }
        elseif ($addrs.Count -gt 0) { $addrs = @($addrs | ForEach-Object { $_ + '（IPv6 链路本地，按主机名访问更稳）' }) }
    }
    Write-Host ("  可用主机名: " + $h.Host)
    Write-Host ("  地址: " + $(if ($addrs.Count -eq 0) { '（DNS 无 A 记录，按主机名/NetBIOS 访问）' } else { ($addrs -join ', ') }))
    $portText = @()
    foreach ($k in @($h.Ports.Keys)) { $portText += ($k.ToString() + '=' + $h.Ports[$k]) }
    Write-Host ("  端口: " + ($portText -join ' '))
    $state[$name] = $h
}

try {
    $state | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $statePath -Encoding UTF8
    Write-Host ("已写入 " + $statePath)
} catch { Write-Host ("写状态失败: " + $_.Exception.Message) }

Write-Host ''
Write-Host '后续用法：'
Write-Host '  中心 API / 预览 : http://<第一台当前 IP>:5000'
Write-Host '  归档 Agent 投送 : .\tools\Run-OnSharePoint.ps1 -RemoteHost <主机名> ...'
Write-Host '  站点 User 访问  : http://<主机/当前 IP>/sites/...  （IP 变了先跑 tools\Fix-AamCurrentIps.ps1）'
Write-Host 'resolve-vms-done'
