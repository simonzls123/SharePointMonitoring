# 生成"真实用户"的 View 审计：用 SPUserToken 以指定用户身份读取文档（对象模型操作默认记 SHAREPOINT\system）。
# 随后直接读审计并跑一次 SOM 采集器，便于端到端核对。ASCII-only。
param(
    [string]$SiteUrl = 'http://win-0hcos5to4j1/sites/ArchTest01',
    [string]$UserLogin = 'CONTOSO\svc-monitoring',
    [string]$ProbeFile = 'audit-probe.txt',
    [string]$CollectorDir = 'C:\SharePointMonitoring\CollectorSom',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\gen-audit-view.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    Write-Host $m
    try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { }
}
try { Add-PSSnapin Microsoft.SharePoint.PowerShell -ErrorAction SilentlyContinue } catch { }

try {
    $site = New-Object Microsoft.SharePoint.SPSite($SiteUrl)
    $web = $site.OpenWeb()
    $user = $web.EnsureUser($UserLogin)
    W ("用户: " + $user.LoginName + "  Token 可用: " + ($null -ne $user.UserToken))

    $list = $null
    foreach ($l in $web.Lists) { if ($l.BaseType -eq 'DocumentLibrary' -and -not $l.Hidden) { $list = $l; break } }
    $file = $list.RootFolder.Files | Where-Object { $_.Name -eq $ProbeFile } | Select-Object -First 1
    if (-not $file) { W "FATAL: 探针文件不存在：$ProbeFile"; exit 2 }
    W ("探针文件: " + $file.ServerRelativeUrl)

    # 以目标用户身份读取三次（产生 View 审计）
    1..3 | ForEach-Object {
        $inner = $site
        $webRef = $web
        $fileRef = $file
        [Microsoft.SharePoint.SPSecurity]::RunWithUser($user.UserToken, [Microsoft.SharePoint.SPCodeToExecute]{
            $stream = $fileRef.OpenBinaryStream()
            $stream.Close()
        })
        Start-Sleep -Milliseconds 500
    }
    W '已以用户身份读取探针文件 3 次'
    $web.Dispose(); $site.Dispose()
} catch { W ("生成审计失败：" + $_.Exception.Message) }

Start-Sleep -Seconds 5
try {
    $site2 = New-Object Microsoft.SharePoint.SPSite($SiteUrl)
    $q = New-Object Microsoft.SharePoint.SPAuditQuery($site2)
    $q.SetRangeStart((Get-Date).AddMinutes(-30))
    $q.SetRangeEnd((Get-Date).AddMinutes(1))
    $entries = $site2.Audit.GetEntries($q)
    $n = 0
    foreach ($e in $entries) {
        if ($n++ -ge 10) { break }
        $login = ''
        try { $login = $site2.RootWeb.AllUsers.GetByID($e.UserId).LoginName } catch { $login = '(unknown)' }
        W ("  {0} | {1} | {2} | {3}" -f $e.Occurred.ToString('HH:mm:ss'), $e.Event, $login, $e.DocLocation)
    }
    W ("审计条目（近 30 分钟，取前 10）：共 " + $n)
    $site2.Dispose()
} catch { W ("复核审计失败：" + $_.Exception.Message) }

W '=== 运行 SOM 采集器（审计源）==='
$exe = Join-Path $CollectorDir 'Access.Collector.exe'
$cfg = Join-Path $CollectorDir 'accesscollector.config.json'
if (Test-Path $exe) {
    $out = & $exe --console --once --config $cfg 2>&1
    foreach ($line in $out) { W ("  " + $line) }
} else { W "未找到采集器：$exe" }
W 'done'
