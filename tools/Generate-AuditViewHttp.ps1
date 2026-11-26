# 用"先质询、后复用连接读文件"的方式产生真实用户 View 审计（对象模型读取不会被审计）。ASCII-only。
param(
    [string]$SiteUrl = 'http://win-0hcos5to4j1/sites/ArchTest01',
    [string]$FileUrl = 'http://win-0hcos5to4j1/sites/ArchTest01/FormServerTemplates/audit-probe.txt',
    [int]$Rounds = 3,
    [string]$CollectorDir = 'C:\SharePointMonitoring\CollectorSom',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\gen-audit-http.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    Write-Host $m
    try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { }
}
Add-Type -AssemblyName System.Net.Http

$handler = New-Object System.Net.Http.HttpClientHandler
$handler.UseProxy = $false
# 凭据从环境变量取（不落仓库）：$env:ARCHIVE_REMOTE_USER / $env:ARCHIVE_REMOTE_PASSWORD
$handler.Credentials = New-Object System.Net.NetworkCredential(
    $(if ($env:ARCHIVE_REMOTE_USER) { ($env:ARCHIVE_REMOTE_USER -split '\\')[-1] } else { 'administrator' }),
    $env:ARCHIVE_REMOTE_PASSWORD,
    $(if ($env:ARCHIVE_REMOTE_USER -match '\\') { ($env:ARCHIVE_REMOTE_USER -split '\\')[0] } else { 'insight' }))
$client = New-Object System.Net.Http.HttpClient($handler)

try {
    $r1 = $client.GetAsync("$SiteUrl/default.aspx").GetAwaiter().GetResult()
    W ("认证握手: default.aspx → HTTP " + [int]$r1.StatusCode)
} catch { W ("握手失败：" + $_.Exception.Message) }

for ($i = 1; $i -le $Rounds; $i++) {
    try {
        $r = $client.GetAsync($FileUrl).GetAwaiter().GetResult()
        $len = $r.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult().Length
        W ("第 {0} 次读取探针: HTTP {1} 长度={2}" -f $i, [int]$r.StatusCode, $len)
    } catch { W ("读取失败：" + $_.Exception.Message) }
    Start-Sleep -Milliseconds 700
}

Start-Sleep -Seconds 6
try {
    Add-PSSnapin Microsoft.SharePoint.PowerShell -ErrorAction SilentlyContinue
    $site = New-Object Microsoft.SharePoint.SPSite($SiteUrl)
    $q = New-Object Microsoft.SharePoint.SPAuditQuery($site)
    $q.SetRangeStart((Get-Date).AddMinutes(-30))
    $q.SetRangeEnd((Get-Date).AddMinutes(1))
    $entries = $site.Audit.GetEntries($q)
    $n = 0
    foreach ($e in $entries) {
        if ($n++ -ge 12) { break }
        $login = ''
        try { $login = $site.RootWeb.AllUsers.GetByID($e.UserId).LoginName } catch { $login = '(unknown)' }
        W ("  {0} | {1} | {2} | {3}" -f $e.Occurred.ToString('HH:mm:ss'), $e.Event, $login, $e.DocLocation)
    }
    W ("审计条目（近 30 分钟，前 12）：显示 " + $n + " 条")
    $site.Dispose()
} catch { W ("复核审计失败：" + $_.Exception.Message) }

W '=== 运行 SOM 采集器（审计源）==='
$exe = Join-Path $CollectorDir 'Access.Collector.exe'
$cfg = Join-Path $CollectorDir 'accesscollector.config.json'
if (Test-Path $exe) {
    foreach ($line in (& $exe --console --once --config $cfg 2>&1)) { W ("  " + $line) }
} else { W "未找到采集器：$exe" }
W 'done'
