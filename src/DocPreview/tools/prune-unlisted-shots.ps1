<#
.SYNOPSIS
删掉截图目录里**没有被报告引用**的 PNG，保证"报告里的图 = 目录里的图"。

.DESCRIPTION
  prod-test.mjs 每步都会截图，但也会顺手留一些过程图（00-initial 等）。
  这些图不在报告里，会让交付物显得杂乱；这里按 manifest.json 精确清理。
#>
[CmdletBinding()]
param([string]$Dir = 'D:\code\SharePointMonitoring\docs\prd-archive-agent\images\docpreview-19-prod')

$ErrorActionPreference = 'Stop'
$manifestPath = Join-Path $Dir 'manifest.json'
if (-not (Test-Path $manifestPath)) { throw "找不到 $manifestPath" }
$manifest = Get-Content $manifestPath -Raw | ConvertFrom-Json

$keep = @{}
foreach ($s in $manifest.scenarios) {
    foreach ($st in $s.steps) { $keep["$($s.id)/$($st.shot)"] = $true }
}

$root = (Resolve-Path $Dir).Path
$removed = 0
foreach ($f in Get-ChildItem $Dir -Recurse -File -Filter *.png) {
    $rel = $f.FullName.Substring($root.Length + 1).Replace('\', '/')
    if (-not $keep.ContainsKey($rel)) {
        Remove-Item -LiteralPath $f.FullName -Force
        $removed++
    }
}

$left = (Get-ChildItem $Dir -Recurse -File -Filter *.png | Measure-Object).Count
Write-Host "清理未被报告引用的截图 $removed 张，剩余 $left 张"
