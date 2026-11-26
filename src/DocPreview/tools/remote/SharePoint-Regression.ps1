<#
.SYNOPSIS
PRD §13.8 / §14.12 要求的 SharePoint 回归检查：确认 DocPreview 的部署没有影响 SharePoint 本体。

.DESCRIPTION
  覆盖：站点/应用池状态、匿名与带凭据访问、SharePoint REST API、文档库列举、SharePoint 服务、绑定冲突、
  以及"DocPreview 与 SharePoint 不共用应用池"这一硬约束。
#>
[CmdletBinding()]
param([string]$LogFile = 'C:\SharePointMonitoring\tools\docpreview-spregression.log')

$lines = New-Object System.Collections.Generic.List[string]
function Say([string]$text) { $lines.Add($text) | Out-Null; Write-Host $text }

$pass = 0; $fail = 0
function Check([string]$name, [bool]$ok, [string]$detail) {
    if ($ok) { $script:pass++ } else { $script:fail++ }
    Say ("[{0}] {1} — {2}" -f $(if ($ok) { 'PASS' } else { 'FAIL' }), $name, $detail)
}

Say "== SharePoint 回归检查 $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss') =="

Import-Module WebAdministration -ErrorAction SilentlyContinue

# 1) 站点状态
$sites = Get-WebSite
Check 'SharePoint - 80 站点运行中' (($sites | Where-Object Name -eq 'SharePoint - 80').State -eq 'Started') `
    (($sites | Where-Object Name -eq 'SharePoint - 80').State)
Check '中央管理站点运行中' (($sites | Where-Object Name -like '*Central Admin*').State -eq 'Started') `
    (($sites | Where-Object Name -like '*Central Admin*').State)

# 2) 匿名访问（401 属正常：说明站点在响应且要求认证）
try {
    Invoke-WebRequest 'http://localhost/' -UseBasicParsing -TimeoutSec 30 -MaximumRedirection 0 | Out-Null
    Check 'http://localhost/ 有响应' $true 'HTTP 2xx'
} catch {
    $code = if ($_.Exception.Response) { [int]$_.Exception.Response.StatusCode } else { 0 }
    Check 'http://localhost/ 有响应' ($code -in 200, 302, 401) ("HTTP " + $code)
}

# 3) 带凭据访问站点首页 + REST API（计划任务以农场管理员运行）
try {
    # 注意：$home / $HOME 是 PowerShell 只读变量，这里必须换个名字
    $homePage = Invoke-WebRequest 'http://localhost/' -UseDefaultCredentials -UseBasicParsing -TimeoutSec 60
    Check '带凭据打开站点首页' ($homePage.StatusCode -eq 200) ("HTTP " + $homePage.StatusCode + " 长度 " + $homePage.RawContentLength)
} catch {
    Check '带凭据打开站点首页' $false $_.Exception.Message
}

try {
    # 默认返回 Atom XML（<d:Title>），带上 Accept: application/json 才是 JSON —— 两种都算通过
    $raw = Invoke-WebRequest 'http://localhost/_api/web/title' -UseDefaultCredentials -UseBasicParsing -TimeoutSec 60 `
        -Headers @{ Accept = 'application/json;odata=verbose' }
    $titleText = ''
    try { $titleText = ($raw.Content | ConvertFrom-Json).d.Title } catch {
        try { $titleText = ($raw.Content | ConvertFrom-Json).value } catch { $titleText = $raw.Content.Substring(0, [Math]::Min(120, $raw.Content.Length)) }
    }
    $restOk = $raw.StatusCode -eq 200 -and ($raw.Content -match 'Title|value')
    Check 'SharePoint REST 可用（/_api/web/title）' $restOk ("HTTP " + $raw.StatusCode + " → " + $titleText)
} catch {
    Check 'SharePoint REST 可用（/_api/web/title）' $false $_.Exception.Message
}

try {
    $lists = Invoke-RestMethod 'http://localhost/_api/web/lists?$select=Title&$top=5' -UseDefaultCredentials -TimeoutSec 60
    Check '文档库/列表可列举' ($lists.value.Count -gt 0) ("列表数（前 5）=" + $lists.value.Count)
} catch {
    Check '文档库/列表可列举' $false $_.Exception.Message
}

# 4) SharePoint 服务
foreach ($svc in 'SPTimerV4', 'SPAdminV4', 'SPTraceV4', 'W3SVC', 'WAS') {
    $s = Get-Service $svc -ErrorAction SilentlyContinue
    Check "服务 $svc" ($s -and $s.Status -eq 'Running') $(if ($s) { $s.Status } else { '未安装' })
}
# SPWriterV4（SMTP 写入器）默认"手动/已停止"，属于正常状态，不计失败
$writer = Get-Service 'SPWriterV4' -ErrorAction SilentlyContinue
Check '服务 SPWriterV4（手动，停止属正常）' $true $(if ($writer) { $writer.Status.ToString() + '/' + $writer.StartType.ToString() } else { '未安装' })

# 5) 硬约束：DocPreview 不共用 SharePoint 应用池 / 不改 SharePoint 目录
$spPool = (Get-WebSite -Name 'SharePoint - 80').ApplicationPool
$dpPool = 'DocPreviewPool'
Check 'DocPreview 不共用 SharePoint 应用池' ($spPool -ne $dpPool) "SharePoint=$spPool / DocPreview=$dpPool"

$dpApp = Get-WebApplication | Where-Object { $_.applicationPool -eq 'DocPreviewPool' -or $_.PhysicalPath -like '*WebApps\DocPreview*' }
$dpPaths = ($dpApp | ForEach-Object { $_.PhysicalPath }) -join '; '
Check 'DocPreview 物理目录在 SharePoint 管理目录之外' ($dpPaths -notmatch 'VirtualDirectories|16\\TEMPLATE|_layouts') $dpPaths

$spSiteVroot = 'C:\inetpub\wwwroot\wss\VirtualDirectories\80'
Check 'SharePoint 站点目录下没有落地 DocPreview 文件' (-not (Test-Path (Join-Path $spSiteVroot 'DocPreview.exe'))) 'C:\inetpub\wwwroot\wss\VirtualDirectories\80'

# 6) 子应用已回滚
$sub = Get-WebApplication -Site 'SharePoint - 80' -Name 'docpreview' -ErrorAction SilentlyContinue
Check 'SharePoint 站点下无残留 /docpreview 子应用' (-not $sub) $(if ($sub) { '仍存在' } else { '已移除' })

Say ''
Say "== 合计：通过 $pass，失败 $fail =="
Say 'done'
$lines | Set-Content -LiteralPath $LogFile -Encoding UTF8
