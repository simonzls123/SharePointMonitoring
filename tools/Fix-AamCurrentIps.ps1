<#
.SYNOPSIS
把"当前主机名 + 当前所有 IPv4"补进 SharePoint Web 应用的 AAM（备用访问映射），
解决测试机（VM）IP 变化后"用户端 URL 打不开（401/502）"的问题。

.DESCRIPTION
现场（2026-09-22）：第二台 SP 服务器 192.0.2.1 → 192.0.2.4，
IIS 站点是 `:80:`（任意主机头），但 AAM 里只有旧地址 http://192.0.2.1，
于是 http://192.0.2.4/ 返回 401、http://WIN-BTK47LMFDFJ/ 返回 502。

本脚本幂等：已存在的 AAM 不重复添加；默认给"第一个 Web 应用"加，
也可以用 -WebAppUrl 指定。加完后打印全部 AAM 供核对。

.EXAMPLE
.\Fix-AamCurrentIps.ps1
.\Fix-AamCurrentIps.ps1 -WebAppUrl http://192.0.2.1/
#>
[CmdletBinding()]
param(
    [string]$WebAppUrl = '',
    [int]$Port = 80,
    # 额外要保留/补充的 URL（例如 IP 变化前的老地址 http://192.0.2.1：
    # 配置库里的网站集/策略/台账、归档 Agent 配置里都还是它，缺了 AAM 就 "找不到 Web 应用程序"）。
    [string[]]$ExtraUrls = @(),
    [switch]$DryRun,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\fix-aam-ips.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    Write-Host $m
    try { Add-Content -LiteralPath $LogPath -Value ("[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m) -Encoding UTF8 } catch { }
}
try { Set-Content -LiteralPath $LogPath -Value ("# fix aam ips " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8 } catch { }

Add-PSSnapin Microsoft.SharePoint.PowerShell -ErrorAction SilentlyContinue

$wa = $null
if ([string]::IsNullOrWhiteSpace($WebAppUrl)) {
    $wa = Get-SPWebApplication | Select-Object -First 1
    if (-not $wa) { W '!!! 没有找到 Web 应用'; W 'fix-aam-ips-done'; return }
    W ('未指定 Web 应用，用第一个：' + $wa.Url)
} else {
    $wa = Get-SPWebApplication -Identity $WebAppUrl
    if (-not $wa) { W ('!!! 找不到 Web 应用 ' + $WebAppUrl); W 'fix-aam-ips-done'; return }
}

$portSuffix = if ($Port -eq 80) { '' } else { ':' + $Port }
$wanted = New-Object System.Collections.Generic.List[string]
# 先把 Web 应用自身的 URL 放进来（它是配置库里所有网站集/策略/代理按 URL 定位的基础；
# 现场事故：补新 IP 之后旧的 AAM 被顶掉，SPSite("http://192.0.2.1/...") 直接报
# "找不到位于 … 的 Web 应用程序"，归档 Agent 的 SOM 操作就全废了）。
$waUrl = $wa.Url.TrimEnd('/')
if ($waUrl) { $wanted.Add($waUrl) }
foreach ($u in $ExtraUrls) {
    foreach ($p in ([string]$u -split '[,;|]')) {
        $v = $p.Trim().TrimEnd('/')
        if ($v -and -not $wanted.Contains($v)) { $wanted.Add($v) }
    }
}
$wanted.Add(('http://{0}{1}' -f $env:COMPUTERNAME.ToLowerInvariant(), $portSuffix))
try {
    foreach ($ip in (Get-NetIPAddress -AddressFamily IPv4 -ErrorAction Stop | Where-Object { $_.IPAddress -ne '127.0.0.1' })) {
        $u = ('http://{0}{1}' -f $ip.IPAddress, $portSuffix)
        if (-not $wanted.Contains($u)) { $wanted.Add($u) }
    }
} catch { W ('读取本机 IP 失败: ' + $_.Exception.Message) }

$existing = @{}
foreach ($a in (Get-SPAlternateURL -WebApplication $wa)) { $existing[$a.PublicUrl.TrimEnd('/')] = $a }

W ''
W '== 处理 =='
foreach ($u in $wanted) {
    if ($existing.ContainsKey($u.TrimEnd('/'))) { W ('  已存在，跳过：' + $u); continue }
    if ($DryRun) { W ('  [DryRun] 会添加：' + $u + ' (Default)'); continue }
    try {
        $null = New-SPAlternateURL -WebApplication $wa -Url $u -Zone Default
        Start-Sleep -Seconds 2
        W ('  已添加 AAM：' + $u + ' zone=Default')
    } catch { W ('  添加失败 ' + $u + ' : ' + $_.Exception.Message) }
}

W ''
W '== 当前 AAM =='
foreach ($a in (Get-SPAlternateURL -WebApplication $wa)) { W ('  {0,-45} zone={1}' -f $a.PublicUrl, $a.Zone) }

W ''
W '== 本机自测（本机 host 直连 80） =='
foreach ($u in $wanted) {
    try {
        $r = Invoke-WebRequest -Uri ($u + '/_layouts/15/start.aspx') -UseDefaultCredentials -MaximumRedirection 0 -TimeoutSec 20 -UseBasicParsing -ErrorAction Stop
        W ('  {0} -> {1}' -f $u, $r.StatusCode)
    } catch {
        $code = ''
        try { $code = [int]$_.Exception.Response.StatusCode } catch { }
        W ('  {0} -> {1}' -f $u, $(if ($code) { $code } else { $_.Exception.Message }))
    }
}

W 'fix-aam-ips-done'
