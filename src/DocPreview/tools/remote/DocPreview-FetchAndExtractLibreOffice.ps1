<#
.SYNOPSIS
在**目标机上**直接下载 LibreOffice MSI 并做管理安装（msiexec /a）解出私有 Runtime。

.DESCRIPTION
  为什么在目标机下载：本机 → 目标机的 SMB 链路实测只有 ~1MB/s，推 489MB 要十几分钟；
  目标机自己的外网/内网镜像通常快得多。而且 PRD §5 要求"不装 MSI"，所以用管理安装解包：
    msiexec /a <msi> /qn TARGETDIR=C:\WebApps\DocPreview\runtime\libreoffice
  产物就是可执行的私有 Runtime（program\soffice.com），不注册服务、不写注册表、不关联文件类型。
#>
[CmdletBinding()]
param(
    [string]$AppDir = 'C:\WebApps\DocPreview',
    [string]$Url = 'https://download.documentfoundation.org/libreoffice/stable/26.2.6/win/x86_64/LibreOffice_26.2.6_Win_x86-64.msi',
    [string]$LogFile = 'C:\SharePointMonitoring\tools\docpreview-lofetch.log'
)

$ErrorActionPreference = 'Stop'
$lines = New-Object System.Collections.Generic.List[string]
function Say([string]$text) { $lines.Add($text) | Out-Null; Write-Host $text }

try {
    Say "== 目标机下载并解包 LibreOffice Runtime $(Get-Date -Format 'HH:mm:ss') =="
    $target = Join-Path $AppDir 'runtime\libreoffice'
    $soffice = Join-Path $target 'program\soffice.com'
    if (Test-Path $soffice) {
        Say "已存在：$soffice"
    } else {
        $installerDir = Join-Path $AppDir '.installers'
        New-Item -ItemType Directory -Path $installerDir -Force | Out-Null
        $msi = Join-Path $installerDir (Split-Path $Url -Leaf)

        # 启用 TLS1.2，老服务器默认可能是 TLS1.0
        [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
        $proxy = [System.Net.WebRequest]::DefaultWebProxy
        Say ("代理：" + $(if ($proxy) { $proxy.GetProxy($Url) } else { '无' }))

        # 优先 BITS（可断点续传、更稳），失败退回 Invoke-WebRequest
        $downloaded = $false
        try {
            Import-Module BitsTransfer -ErrorAction Stop
            Say "使用 BITS 下载 $Url"
            $sw = [Diagnostics.Stopwatch]::StartNew()
            Start-BitsTransfer -Source $Url -Destination $msi -Description 'LibreOffice MSI' -ErrorAction Stop
            $sw.Stop()
            $downloaded = $true
            Say ("BITS 完成，用时 {0:N0}s" -f $sw.Elapsed.TotalSeconds)
        } catch {
            Say ("BITS 失败：" + $_.Exception.Message + "，改用 Invoke-WebRequest")
        }
        if (-not $downloaded) {
            $sw = [Diagnostics.Stopwatch]::StartNew()
            Invoke-WebRequest -Uri $Url -OutFile $msi -UseBasicParsing -TimeoutSec 3600
            $sw.Stop()
            Say ("下载完成，用时 {0:N0}s" -f $sw.Elapsed.TotalSeconds)
        }
        Say ("MSI 大小 {0:N1} MB" -f ((Get-Item $msi).Length / 1MB))

        Say '管理安装解包（不安装到系统）…'
        $sw2 = [Diagnostics.Stopwatch]::StartNew()
        New-Item -ItemType Directory -Path $target -Force | Out-Null
        $p = Start-Process msiexec.exe -ArgumentList @('/a', $msi, '/qn', "TARGETDIR=$target", '/l*v', (Join-Path $installerDir 'extract.log')) -Wait -PassThru -WindowStyle Hidden
        $sw2.Stop()
        Say ("msiexec /a 退出码 = $($p.ExitCode)，用时 {0:N0}s" -f $sw2.Elapsed.TotalSeconds)
    }

    if (-not (Test-Path $soffice)) { throw "解包后仍找不到 $soffice" }
    $version = (& $soffice --version 2>&1 | Out-String).Trim()
    Say "soffice --version => $version"
    Say ("Runtime 大小 {0:N0} MB" -f ((Get-ChildItem $target -Recurse -File | Measure-Object Length -Sum).Sum / 1MB))

    Say '清理大文件（MSI 副本与 help）…'
    Get-ChildItem $target -Filter '*.msi' -File -ErrorAction SilentlyContinue | ForEach-Object { Say ("  删除 " + $_.Name); Remove-Item $_.FullName -Force }
    $help = Join-Path $target 'help'
    if (Test-Path $help) { Remove-Item $help -Recurse -Force }
    Say ("清理后 {0:N0} MB" -f ((Get-ChildItem $target -Recurse -File | Measure-Object Length -Sum).Sum / 1MB))
} catch {
    Say ("!! 失败：" + $_.Exception.Message)
} finally {
    Say 'done'
    $lines | Set-Content -LiteralPath $LogFile -Encoding UTF8
}
