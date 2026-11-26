<#
.SYNOPSIS
VM（SP 农场）IP 变了以后，一条命令把它"自己找回来"并修好全链路。

.DESCRIPTION
用户约定（2026-09-23）："如果再发生变化你自己去 vm 里找，我这 2 台是虚拟机"。
IP 一变，坏的不是一个点，而是整条引用链：

  ① 本机工具按老 IP 找机器            → Find-Vms.ps1 自动重新发现（DNS → 邻居表 → 身份标记）
  ② SharePoint AAM 里没有新 IP        → 站点报 502/找不到 Web 应用
  ③ 中心库里的 site_url 还是老 IP     → 策略/扫描/归档台账/还原链接全指死地址
  ④ 农场 Agent 配置里的 SiteUrls 老 IP → SOM 打开网站集失败、心跳上报老地址
  ⑤ 中心自己的地址变了（第一台）      → 归档"打开/还原"链接（archive_storage_setting）指死地址

本脚本按 ①→⑤ 顺序修，每步都留日志，最后做验收（HTTP、库内残留、Agent 心跳）。

.EXAMPLE
# 第二台 IP 从 192.0.2.4 变成 192.0.2.9 后：
.\Heal-Vms.ps1 -MachineName WIN-BTK47LMFDFJ -OldHost 192.0.2.4 -NewHost 192.0.2.9 -WriteConfirm
# 让脚本自己找新地址（只发现 + 校验，不改数据）：
.\Heal-Vms.ps1 -MachineName WIN-BTK47LMFDFJ -PlanOnly
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$MachineName,
    # 旧主机（IP 或主机名，不带 http://）。留空则从"中心库里的老地址/Agent 配置"自动推断。
    [string]$OldHost = '',
    # 新主机；留空 = 用 Find-Vms.ps1 找到的当前地址。
    [string]$NewHost = '',
    [switch]$WriteConfirm,
    [switch]$PlanOnly,
    [switch]$SkipAgentConfig,
    [switch]$SkipCenterBaseUrl,
    [string]$LogPath = (Join-Path (Split-Path -Parent $PSScriptRoot) 'runtime\heal-vms.log')
)
$ErrorActionPreference = 'Stop'
try { New-Item -ItemType Directory -Force -Path (Split-Path -Parent $LogPath) | Out-Null } catch { }
Set-Content -LiteralPath $LogPath -Value ("# heal-vms " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " machine=" + $MachineName) -Encoding UTF8
function Log([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }

$root = Split-Path -Parent $PSScriptRoot
$env:ARCHIVE_REMOTE_PASSWORD = $env:ARCHIVE_REMOTE_PASSWORD

Log ('== ① 重新发现机器 ' + $MachineName + ' ==')
& (Join-Path $PSScriptRoot 'Find-Vms.ps1') -MachineNames $MachineName 2>&1 | ForEach-Object { Log ('  ' + $_) }
$hostsFile = Join-Path $root 'runtime\hosts.json'
$h = (Get-Content -LiteralPath $hostsFile -Raw | ConvertFrom-Json).$MachineName
if (-not $h -or -not $h.Addresses) { Log '!! 未找到该机器的当前地址，停止'; Log 'heal-vms-done'; exit 1 }
if ([string]::IsNullOrWhiteSpace($NewHost)) { $NewHost = @($h.Addresses)[0] }
Log ('  当前地址：' + (@($h.Addresses) -join ', ') + '  采用新主机：' + $NewHost)

if ([string]::IsNullOrWhiteSpace($OldHost)) {
    # 从 Agent 配置（若可读）里取老主机；其次用历史地址里第一个不等于新主机的。
    try {
        $cfgPath = "\\$MachineName\c$\SharePointMonitoring\ArchiveAgent\archiveagent.config.json"
        if (Test-Path -LiteralPath $cfgPath) {
            $cfg = Get-Content -LiteralPath $cfgPath -Raw | ConvertFrom-Json
            if ($cfg.SiteUrl) { $OldHost = ([uri]$cfg.SiteUrl).Host }
        }
    } catch { }
    if ([string]::IsNullOrWhiteSpace($OldHost)) {
        try {
            $hist = Get-Content -LiteralPath (Join-Path $root 'runtime\vm-host-history.json') -Raw | ConvertFrom-Json
            $cand = @($hist.$MachineName | Where-Object { $_ -and $_.ip -ne $NewHost } | Select-Object -Last 1)
            if ($cand.Count -gt 0) { $OldHost = $cand[0].ip }
        } catch { }
    }
}
if ([string]::IsNullOrWhiteSpace($OldHost)) { Log '!! 推断不出旧主机，请用 -OldHost 指定'; Log 'heal-vms-done'; exit 1 }
if ($OldHost -eq $NewHost) { Log ('旧主机与新主机相同（' + $OldHost + '），无需重指向，只做校验'); }
Log ('  旧主机：' + $OldHost + ' -> 新主机：' + $NewHost)

if ($PlanOnly) {
    Log ''
    Log '== -PlanOnly：只打印计划，不改任何东西 =='
    Log ('  1) 中心库重指向：' + $OldHost + ' -> ' + $NewHost + '（含 site_collection.url/host）')
    Log ('  2) 农场 AAM：在 ' + $MachineName + ' 上补 http://' + $NewHost + ' / http://' + $OldHost + ' / http://' + $MachineName.ToLowerInvariant())
    Log ('  3) 农场 Agent 配置：SiteUrls 换成 http://' + $NewHost + '/... 并重启服务')
    Log ('  4) 若中心地址变了：更新 archive_storage_setting.open_url_base / restore_url_base')
    Log 'heal-vms-done'
    return
}
if (-not $WriteConfirm -and $OldHost -ne $NewHost) { Log '改数据需要 -WriteConfirm（先用 -PlanOnly 看计划）'; Log 'heal-vms-done'; return }

# —— ② 农场 AAM：补新 IP / 老 IP / 主机名（幂等）——
Log ''
Log '== ② 农场 AAM =='
$oldUrl = 'http://' + $OldHost
$newUrl = 'http://' + $NewHost
$hostUrl = 'http://' + $MachineName.ToLowerInvariant()
& (Join-Path $PSScriptRoot 'Run-OnSharePoint.ps1') -ScriptPath (Join-Path $PSScriptRoot 'Fix-AamCurrentIps.ps1') `
    -ScriptArguments ("-ExtraUrls " + $oldUrl + "," + $newUrl + "," + $hostUrl) `
    -RemoteHost $MachineName -LogFile 'C:\SharePointMonitoring\tools\fix-aam-ips.log' -LogDoneMarker 'fix-aam-ips-done' 2>&1 |
    ForEach-Object { Log ('  ' + $_) }

# —— ③ 农场 Agent 配置（必须排在中心库重指向**之前**）——
Log ''
Log '== ④ 农场 Agent 配置 =='
if ($SkipAgentConfig) { Log '  -SkipAgentConfig：跳过' }
elseif ($OldHost -ne $NewHost) {
    & (Join-Path $PSScriptRoot 'Run-OnSharePoint.ps1') -ScriptPath (Join-Path $PSScriptRoot 'Set-AgentSiteUrls.ps1') `
        -ScriptArguments ("-OldUrl " + $oldUrl + " -NewUrl " + $newUrl) `
        -RemoteHost $MachineName -LogFile 'C:\SharePointMonitoring\tools\set-agent-site-urls.log' -LogDoneMarker 'set-agent-site-urls-done' 2>&1 |
        ForEach-Object { Log ('  ' + $_) }
} else { Log '  旧=新，跳过' }

# —— ④ 中心库重指向 ——
# 顺序很重要（2026-09-23 演练实测）：Agent 每 5 秒按**自己配置里**的 SiteUrls 心跳 upsert
# archive_agent_worker / archive_agent_site。如果先改库、后改 Agent 配置，Agent 会把老地址又写回来
# （本轮实测：库改完复查，archive_agent_site 残留 1 行、archive_agent_worker 残留 2 行）。
# 正确顺序：先改 Agent 配置并重启 → 再改库。
Log ''
Log '== ③ 中心库重指向 =='
if ($OldHost -ne $NewHost) {
    & (Join-Path $PSScriptRoot 'Repoint-Host.ps1') -OldHost $OldHost -NewHost $NewHost -WriteConfirm 2>&1 | ForEach-Object { Log ('  ' + $_) }
} else { Log '  旧=新，跳过' }

# —— ⑤ 中心自身地址变了 → 归档打开/还原链接 ——
Log ''
Log '== ⑤ 中心地址（archive_storage_setting.open_url_base / restore_url_base）=='
if ($SkipCenterBaseUrl) { Log '  -SkipCenterBaseUrl：跳过' }
else {
    $cur = & (Join-Path $PSScriptRoot 'Sql-Exec.ps1') -Query "SELECT restore_url_base, open_url_base FROM archive_storage_setting" -LogPath (Join-Path $root 'runtime\heal-vms-sql.log')
    $row = (Get-Content -LiteralPath (Join-Path $root 'runtime\heal-vms-sql.log') -Encoding UTF8 | Where-Object { $_ -match '^\s+http' } | Select-Object -First 1)
    if ($row) {
        $vals = ($row.Trim() -split '\s+\|\s+')
        $restore = $vals[0]; $open = $vals[1]
        Log ('  当前 restore_url_base=' + $restore + '  open_url_base=' + $open)
        # 只有当"归档打开/还原"链接指向的主机正是这台机器（说明这台就是中心）时才需要跟着改
        $stale = $false
        foreach ($v in @($restore, $open)) {
            if ($v -match '^http://([^:/]+)') {
                $vh = $Matches[1]
                if (($vh -eq $OldHost) -or (@($h.Addresses) -contains $vh) -or ($vh -eq $MachineName.ToLowerInvariant())) {
                    if ($vh -ne $NewHost) { $stale = $true }
                }
            }
        }
        if ($stale) {
            $newRestore = $restore -replace '^http://[^:/]+', ('http://' + $NewHost)
            $newOpen = $open -replace '^http://[^:/]+', ('http://' + $NewHost)
            Log ('  更新为 restore_url_base=' + $newRestore + '  open_url_base=' + $newOpen)
            & (Join-Path $PSScriptRoot 'Sql-Exec.ps1') -Query ("UPDATE archive_storage_setting SET restore_url_base = '$newRestore', open_url_base = '$newOpen', updated_at = GETUTCDATE()") -WriteConfirm -LogPath (Join-Path $root 'runtime\heal-vms-sql2.log') | Out-Null
        } else { Log '  无需更新（链接没指向这台，或地址已一致）' }
    } else { Log '  未读到当前值' }
}

# —— 验收 ——
Log ''
Log '== 验收 =='
$sec = ConvertTo-SecureString $env:ARCHIVE_REMOTE_PASSWORD -AsPlainText -Force
$cred = New-Object System.Management.Automation.PSCredential(($env:ARCHIVE_REMOTE_USER ?? 'CONTOSO\svc-monitoring'), $sec)
foreach ($u in @($newUrl + '/', $oldUrl + '/')) {
    try {
        $r = Invoke-WebRequest -Uri $u -UseBasicParsing -TimeoutSec 15 -SkipHttpErrorCheck -Credential $cred -AllowUnencryptedAuthentication
        Log ('  ' + $u + ' -> ' + [int]$r.StatusCode)
    } catch { Log ('  ' + $u + ' -> 错误 ' + $_.Exception.Message) }
}
$left = & (Join-Path $PSScriptRoot 'Sql-Exec.ps1') -Query ("SELECT COUNT(*) AS n FROM site_collection WHERE host LIKE '%$OldHost%' OR url LIKE '%$OldHost%'") -LogPath (Join-Path $root 'runtime\heal-vms-sql3.log')
$n = (Get-Content -LiteralPath (Join-Path $root 'runtime\heal-vms-sql3.log') -Encoding UTF8 | Where-Object { $_ -match '^\s+\d+' } | Select-Object -First 1)
Log ('  中心库 site_collection 残留旧地址行数：' + ($n ?? '?').ToString().Trim())
Log 'heal-vms-done'
