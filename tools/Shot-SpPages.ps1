<#
.SYNOPSIS
在 SP 服务器本地用 Edge 无头模式截 SP 页面（以 CONTOSO\svc-monitoring 身份、Windows 集成认证），
用于"归档占位在 SP 页面里长什么样"的取证截图。

.DESCRIPTION
为什么在服务器本地跑：SP 站点关闭匿名且用 Windows 认证，客户端机器（非域用户）过不了认证；
服务器上的计划任务本身以农场管理员运行，Edge 会带上当前身份，`--headless=new --screenshot` 直接出图。
#>
[CmdletBinding()]
param(
    [string[]]$Urls = @(),
    # 命令行传数组容易被 .cmd 引号规则吃掉 → 支持用分号分隔的单字符串（推荐从计划任务调用）
    [string]$UrlList = '',
    [string]$OutDir = 'C:\SharePointMonitoring\tools\shots',
    [int]$Width = 1600,
    [int]$Height = 1200,
    [int]$WaitMs = 9000,
    # 无头 Edge 在服务会话里用默认配置目录会挂住（现场实测：一直不退出、截图为空）→ 每次用独立临时配置目录
    [string]$UserDataDir = "$env:TEMP\edgeshot",
    # 同时把渲染后的 DOM 存成 .html：既方便排障，也能作为"页面上确实列出了这些文件"的证据
    [switch]$DumpDom,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\shot-sp.log'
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
if (-not $edge) { W '找不到 Edge，退出'; W 'shot-sp-done'; return }
if (-not [string]::IsNullOrWhiteSpace($UrlList)) {
    $Urls = @($UrlList -split ';' | ForEach-Object { $_.Trim() } | Where-Object { $_ })
}
if (-not (Test-Path -LiteralPath $OutDir)) { New-Item -ItemType Directory -Path $OutDir -Force | Out-Null }
if (-not (Test-Path -LiteralPath $UserDataDir)) { New-Item -ItemType Directory -Path $UserDataDir -Force | Out-Null }

$i = 0
foreach ($u in $Urls) {
    if ([string]::IsNullOrWhiteSpace($u)) { continue }
    $i++
    # 传进来的 URL 允许带空格（命令行里最难传），这里做最小限度的 URL 编码：只把空格换成 %20
    $encoded = $u.Trim().Replace(' ', '%20')
    $name = ($encoded -replace '[^A-Za-z0-9]+', '_').Trim('_')
    if ($name.Length -gt 80) { $name = $name.Substring($name.Length - 80) }
    $file = Join-Path $OutDir ("{0:d2}-{1}.png" -f $i, $name)
    if (Test-Path -LiteralPath $file) { Remove-Item -LiteralPath $file -Force -ErrorAction SilentlyContinue }
    $profile = Join-Path $UserDataDir ("p" + $i)
    $args = @('--headless=new', '--disable-gpu', '--hide-scrollbars', '--no-first-run', '--disable-extensions',
              '--no-default-browser-check', "--user-data-dir=$profile",
              "--window-size=$Width,$Height",
              "--screenshot=$file", $encoded)
    if ($WaitMs -gt 0) { $args = @('--headless=new', '--disable-gpu', '--hide-scrollbars', '--no-first-run',
              '--no-default-browser-check', "--user-data-dir=$profile",
              "--window-size=$Width,$Height", "--virtual-time-budget=$WaitMs",
              "--screenshot=$file", $encoded) }
    W ("截图 {0} → {1}" -f $encoded, $file)
    $errFile = Join-Path $OutDir (($name) + '.err.txt')
    $p = Start-Process -FilePath $edge -ArgumentList $args -PassThru -WindowStyle Hidden `
        -RedirectStandardError $errFile -RedirectStandardOutput (Join-Path $OutDir (($name) + '.out.txt'))
    if (-not $p.WaitForExit(60000)) { W '  Edge 超时（60s），强杀'; Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue }
    if (Test-Path -LiteralPath $file) {
        W ("  已生成 {0}（{1:N0} 字节）" -f $file, (Get-Item -LiteralPath $file).Length)
    } else { W "  失败：未生成截图" }
    if ($DumpDom) {
        $domFile = Join-Path $OutDir (($name) + '.html')
        $domArgs = @('--headless=new', '--disable-gpu', '--no-first-run', '--no-default-browser-check',
                     "--user-data-dir=$profile", '--dump-dom', $encoded)
        $dp = Start-Process -FilePath $edge -ArgumentList $domArgs -PassThru -WindowStyle Hidden `
            -RedirectStandardOutput $domFile -RedirectStandardError (Join-Path $OutDir (($name) + '.dom.err.txt'))
        if (-not $dp.WaitForExit(60000)) { Stop-Process -Id $dp.Id -Force -ErrorAction SilentlyContinue }
        if (Test-Path -LiteralPath $domFile) {
            $dom = Get-Content -LiteralPath $domFile -Raw -Encoding UTF8
            W ("  DOM 大小 {0:N0} 字符；含 deep-office-document.docx？{1}；含 Login/登录？{2}" -f
                $dom.Length, ($dom -match 'deep-office|whole-r1|speed-50mb|access-f'), ($dom -match '登录|Sign in|Login'))
        }
    }
}
W 'shot-sp-done'
