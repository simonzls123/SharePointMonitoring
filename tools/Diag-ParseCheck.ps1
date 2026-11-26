<#
.SYNOPSIS
用服务器上的 Windows PowerShell 5.1 解析器检查指定脚本能否解析（排查"投送后秒退 exit=1"）。
#>
[CmdletBinding()]
param(
    [string[]]$Paths = @('C:\SharePointMonitoring\tools\Deploy-OnlineOpen.ps1'),
    [string]$LogPath = 'C:\SharePointMonitoring\tools\diag-parse.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}
W ("PSVersion = {0}" -f $PSVersionTable.PSVersion)
foreach ($p in $Paths) {
    if (-not (Test-Path -LiteralPath $p)) { W "不存在：$p"; continue }
    $bytes = [IO.File]::ReadAllBytes($p)
    $bom = if ($bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF) { '有 BOM' } else { '无 BOM' }
    $errs = $null; $toks = $null
    [void][System.Management.Automation.Language.Parser]::ParseFile($p, [ref]$toks, [ref]$errs)
    if ($errs -and $errs.Count -gt 0) {
        W ("{0}：{1}，解析失败 {2} 处" -f $p, $bom, $errs.Count)
        foreach ($e in $errs) { W ("  行 {0}：{1}" -f $e.Extent.StartLineNumber, $e.Message) }
    } else {
        W ("{0}：{1}，解析通过" -f $p, $bom)
    }
}
W "diag-parse-done"
