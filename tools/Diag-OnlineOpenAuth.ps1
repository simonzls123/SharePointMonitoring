<#
.SYNOPSIS
诊断只读代理（OnlineOpen 模块）的 401 行为：是不是把 IIS 的认证质询（WWW-Authenticate）打断，
导致浏览器/普通客户端永远拿不到机会认证 → 页面点开归档文件直接 401/空白。

对比 4 种取法：
  ① 站点首页（不经模块）不带凭据 / 带凭据
  ② 归档文件（经模块）不带凭据 / 带凭据
并打印响应头里的 WWW-Authenticate / X-Archive-* ，以及中心"打开观测"里的 deniedAnonymous 计数。
#>
[CmdletBinding()]
param(
    [string]$SiteUrl = 'http://win-0hcos5to4j1/sites/ArchTest01',
    [string]$FileUrl = 'http://win-0hcos5to4j1/sites/ArchTest01/Shared Documents/deep-r3/deep-office-document.docx',
    [string]$CenterBaseUrl = 'http://127.0.0.1:5000',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\diag-onlineopen-auth.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}
function Probe([string]$label, [string]$url, [bool]$useCreds) {
    try {
        $req = [System.Net.HttpWebRequest]::Create($url)
        $req.Method = 'GET'
        $req.Timeout = 30000
        $req.AllowAutoRedirect = $false
        if ($useCreds) { $req.Credentials = [System.Net.CredentialCache]::DefaultCredentials; $req.PreAuthenticate = $true }
        $resp = $req.GetResponse()
        try { W ("{0} → HTTP {1}；WWW-Authenticate：[{2}]；X-Archive-ReadOnly：[{3}]；长度 {4}" -f
                $label, [int]$resp.StatusCode, $resp.Headers['WWW-Authenticate'], $resp.Headers['X-Archive-ReadOnly'], $resp.ContentLength) }
        finally { $resp.Close() }
    } catch [System.Net.WebException] {
        $r = $_.Exception.Response
        if ($r) { W ("{0} → HTTP {1}；WWW-Authenticate：[{2}]；X-Archive-ReadOnly：[{3}]" -f
                    $label, [int]$r.StatusCode, $r.Headers['WWW-Authenticate'], $r.Headers['X-Archive-ReadOnly']) }
        else { W ("{0} → 失败：{1}" -f $label, $_.Exception.Message) }
    } catch { W ("{0} → 失败：{1}" -f $label, $_.Exception.Message) }
}
W ("身份：" + [System.Security.Principal.WindowsIdentity]::GetCurrent().Name)
Probe '① 首页（带凭据）    ' $SiteUrl  $true
Probe '② 首页（不带凭据）  ' $SiteUrl  $false
Probe '③ 归档文件（带凭据）' $FileUrl  $true
Probe '④ 归档文件（不带凭据）' $FileUrl $false
try {
    $s = Invoke-RestMethod -Uri "$CenterBaseUrl/api/archive/open-audit/stats?windowHours=1" -Headers @{ 'X-User' = 'CONTOSO\svc-monitoring' } -TimeoutSec 30
    W ("中心打开观测（近 1 小时）：总计 {0}；匿名拒绝 {1}；无权限拒绝 {2}；错误 {3}" -f $s.totalAll, $s.deniedAnonymous, $s.deniedNoPermission, $s.errors)
} catch { W ("打开观测查询失败：" + $_.Exception.Message) }
W 'diag-onlineopen-auth-done'
