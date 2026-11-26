<#
.SYNOPSIS
逐文件增量同步到目标机（替代 robocopy —— 实测 robocopy 在这条 SMB 链路上会卡死）。

.DESCRIPTION
  只传"目标缺失 或 长度/时间不同"的文件；每个文件单独 Copy-Item，失败不影响其它文件，
  最后打印统计。相比整目录 robocopy，既不会卡死，也不会重复传已存在的几百 MB。

.EXAMPLE
  ./sync-incremental.ps1 -Source D:\...\output\center-stage -Destination \\192.0.2.3\c$\SharePointMonitoring\stage-center
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$Source,
    [Parameter(Mandatory = $true)][string]$Destination,
    [string[]]$ExcludeDir = @(),
    [switch]$WhatIfOnly
)

$ErrorActionPreference = 'Stop'
$srcRoot = (Resolve-Path $Source).Path
if (-not (Test-Path $Destination)) { New-Item -ItemType Directory -Path $Destination -Force | Out-Null }
$destRoot = (Resolve-Path $Destination).Path.TrimEnd('\')

$copied = 0; $skipped = 0; $failed = 0; $bytes = 0
$sw = [Diagnostics.Stopwatch]::StartNew()

foreach ($file in Get-ChildItem $srcRoot -Recurse -File) {
    $rel = $file.FullName.Substring($srcRoot.Length + 1)
    if ($ExcludeDir.Count -and ($ExcludeDir | Where-Object { $rel.StartsWith($_, [StringComparison]::OrdinalIgnoreCase) })) { continue }
    $target = Join-Path $destRoot $rel

    $need = $true
    if (Test-Path -LiteralPath $target) {
        try {
            $t = Get-Item -LiteralPath $target
            $need = ($t.Length -ne $file.Length) -or ($t.LastWriteTimeUtc -ne $file.LastWriteTimeUtc)
        } catch { $need = $true }
    }
    if (-not $need) { $skipped++; continue }
    if ($WhatIfOnly) { Write-Host "  [whatif] $rel"; $copied++; continue }

    try {
        $dir = Split-Path $target -Parent
        if (-not (Test-Path -LiteralPath $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
        Copy-Item -LiteralPath $file.FullName -Destination $target -Force
        $copied++; $bytes += $file.Length
        if ($copied % 20 -eq 0) { Write-Host ("  已同步 {0} 个文件 / {1:N1} MB…" -f $copied, ($bytes / 1MB)) }
    } catch {
        $failed++
        Write-Warning ("失败 " + $rel + " : " + $_.Exception.Message)
    }
}

$sw.Stop()
Write-Host ("增量同步完成：传输 {0} 个 / {1:N1} MB，跳过 {2} 个（已一致），失败 {3} 个，用时 {4:N0}s" -f `
    $copied, ($bytes / 1MB), $skipped, $failed, $sw.Elapsed.TotalSeconds)
if ($failed -gt 0) { exit 1 }
