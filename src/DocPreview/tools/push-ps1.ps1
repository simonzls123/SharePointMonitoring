<#
.SYNOPSIS
把 .ps1 以 **UTF-8 with BOM** 写到目标机（本机 Copy-Item 会写成无 BOM，目标机 PS 5.1 会按 ANSI 解析导致中文串报错）。
.EXAMPLE
  ./push-ps1.ps1 -Path src/DocPreview/tools/remote/Install-Ftp.ps1 -TargetHost 192.0.2.3 -RemoteDir C:\SharePointMonitoring\tools
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string[]]$Path,
    [string]$TargetHost = '192.0.2.3',
    [string]$RemoteDir = 'C:\SharePointMonitoring\tools'
)
$ErrorActionPreference = 'Stop'
$unc = "\\$TargetHost\c$\" + ($RemoteDir -replace '^[A-Za-z]:\\', '')
if (-not (Test-Path $unc)) { New-Item -ItemType Directory -Path $unc -Force | Out-Null }
foreach ($p in $Path) {
    $full = (Resolve-Path $p).Path
    $text = Get-Content -LiteralPath $full -Raw -Encoding UTF8
    $dst = Join-Path $unc (Split-Path $full -Leaf)
    [System.IO.File]::WriteAllText($dst, $text, (New-Object System.Text.UTF8Encoding($true)))
    Write-Host ("已投送（UTF-8 BOM）: " + $dst)
}
