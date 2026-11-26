<#
.SYNOPSIS
诊断：服务器上无头 Edge 抓 SP 页面为空 —— 是否因为没带 Windows 凭据（401）。
对比三种取法：.NET 带默认凭据 / Edge 默认 / Edge 加 auth-server-whitelist。
#>
[CmdletBinding()]
param(
    [string]$Url = 'http://192.0.2.3/',
    [string]$OutDir = 'C:\SharePointMonitoring\tools\shots',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\diag-edgeauth.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}
if (-not (Test-Path -LiteralPath $OutDir)) { New-Item -ItemType Directory -Path $OutDir -Force | Out-Null }
$edge = 'C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe'
$host_ = ([Uri]$Url).Host

W '--- 1) .NET（UseDefaultCredentials）---'
try {
    $r = Invoke-WebRequest -Uri $Url -UseDefaultCredentials -TimeoutSec 30 -UseBasicParsing
    W ("  HTTP {0}，长度 {1} 字节，含 SharePoint？{2}" -f [int]$r.StatusCode, $r.RawContentLength, ($r.Content -match 'SharePoint|spPageContextInfo'))
} catch { W ("  失败：" + $_.Exception.Message) }

W '--- 2) Edge 无头（默认，不带白名单）---'
$out2 = Join-Path $OutDir 'auth-default.html'
$a2 = @('--headless=new', '--disable-gpu', '--no-proxy-server', '--no-first-run',
        "--user-data-dir=$env:TEMP\edgeshot\auth2", '--dump-dom', $Url)
$p2 = Start-Process -FilePath $edge -ArgumentList $a2 -PassThru -WindowStyle Hidden -RedirectStandardOutput $out2 -RedirectStandardError (Join-Path $OutDir 'auth-default.err.txt')
if (-not $p2.WaitForExit(40000)) { Stop-Process -Id $p2.Id -Force -ErrorAction SilentlyContinue; W '  超时(40s)' }
$t2 = if (Test-Path $out2) { Get-Content $out2 -Raw -Encoding UTF8 } else { '' }
W ("  DOM {0} 字符；含 SharePoint？{1}" -f $t2.Length, ($t2 -match 'SharePoint|spPageContextInfo'))

W '--- 3) Edge 无头 + auth-server-whitelist（让 Chromium 走 OS 集成认证）---'
$out3 = Join-Path $OutDir 'auth-whitelist.html'
$a3 = @('--headless=new', '--disable-gpu', '--no-proxy-server', '--no-first-run',
        "--auth-server-whitelist=$host_", "--auth-negotiate-delegate-whitelist=$host_",
        "--user-data-dir=$env:TEMP\edgeshot\auth3", '--dump-dom', $Url)
$p3 = Start-Process -FilePath $edge -ArgumentList $a3 -PassThru -WindowStyle Hidden -RedirectStandardOutput $out3 -RedirectStandardError (Join-Path $OutDir 'auth-whitelist.err.txt')
if (-not $p3.WaitForExit(40000)) { Stop-Process -Id $p3.Id -Force -ErrorAction SilentlyContinue; W '  超时(40s)' }
$t3 = if (Test-Path $out3) { Get-Content $out3 -Raw -Encoding UTF8 } else { '' }
W ("  DOM {0} 字符；含 SharePoint？{1}" -f $t3.Length, ($t3 -match 'SharePoint|spPageContextInfo'))
if ($t3.Length -gt 100) { W ("  片段：" + (($t3 -replace '\s+', ' ').Substring(0, [Math]::Min(200, $t3.Length)))) }
W ("  当前身份：" + [System.Security.Principal.WindowsIdentity]::GetCurrent().Name)
W 'diag-edgeauth-done'
