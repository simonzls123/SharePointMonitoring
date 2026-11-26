<#
.SYNOPSIS
诊断：服务器上用 Edge 无头抓 SP 页面 DOM 为什么是空的（单标签主机名/代理/认证都可能）。
对若干候选 URL 依次 --dump-dom，打印 DOM 长度与片段 + stderr 里的网络错误。
#>
[CmdletBinding()]
param(
    [string[]]$Urls = @(
        'http://192.0.2.3/',
        'http://192.0.2.3/sites/ArchTest01/UploadSpeedTest',
        'http://win-0hcos5to4j1/sites/ArchTest01/UploadSpeedTest'
    ),
    [string]$OutDir = 'C:\SharePointMonitoring\tools\shots',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\diag-edgedom.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}
$edge = @('C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe',
          'C:\Program Files\Microsoft\Edge\Application\msedge.exe') |
        Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
if (-not $edge) { W '找不到 Edge'; W 'diag-edgedom-done'; return }
if (-not (Test-Path -LiteralPath $OutDir)) { New-Item -ItemType Directory -Path $OutDir -Force | Out-Null }

$i = 0
foreach ($u in $Urls) {
    $i++
    $domFile = Join-Path $OutDir ("dom{0}.html" -f $i)
    $errFile = Join-Path $OutDir ("dom{0}.err.txt" -f $i)
    $profile = Join-Path $env:TEMP ("edgeshot\dom" + $i)
    $a = @('--headless=new', '--disable-gpu', '--no-proxy-server', '--no-first-run',
           '--no-default-browser-check', "--user-data-dir=$profile", '--dump-dom', $u)
    $p = Start-Process -FilePath $edge -ArgumentList $a -PassThru -WindowStyle Hidden `
        -RedirectStandardOutput $domFile -RedirectStandardError $errFile
    if (-not $p.WaitForExit(45000)) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue; W ("{0} → 45s 超时" -f $u) }
    $txt = if (Test-Path -LiteralPath $domFile) { Get-Content -LiteralPath $domFile -Raw -Encoding UTF8 } else { '' }
    $flat = ($txt -replace '\s+', ' ')
    W ("{0} → DOM {1} 字符" -f $u, $txt.Length)
    if ($flat.Length -gt 0) { W ("   片段：" + $flat.Substring(0, [Math]::Min(200, $flat.Length))) }
    W ("   含 SharePoint 关键字：{0}；含文件/库名：{1}；含登录页：{2}" -f
        ($flat -match 'SharePoint|spPageContextInfo|<title>'),
        ($flat -match 'UploadSpeedTest|speed-50mb|Upload.aspx|AllItems'),
        ($flat -match 'Sign in|登录|401|401 UNAUTHORIZED'))
    if (Test-Path -LiteralPath $errFile) {
        $e = Get-Content -LiteralPath $errFile -Raw
        $net = @($e -split "`r?`n" | Where-Object { $_ -match 'ERR_|net::' } | Select-Object -First 3)
        if ($net.Count -gt 0) { W ("   stderr 网络错误：" + ($net -join ' | ')) }
    }
}
W 'diag-edgedom-done'
