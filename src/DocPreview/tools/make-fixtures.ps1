<#
.SYNOPSIS
准备 DocPreview 端到端测试夹具（现代格式样本 + 老格式样本 + 损坏样本 + 大文件）。

.EXAMPLE
  ./make-fixtures.ps1 -OutDir D:\...\output\docpreview-test\files -SofficePath D:\...\lo-runtime\program\soffice.com
#>
[CmdletBinding()]
param(
    [string]$OutDir = 'D:\code\SharePointMonitoring\output\docpreview-test\files',
    [string]$SofficePath = 'D:\code\SharePointMonitoring\output\lo-runtime\program\soffice.com',
    [switch]$SkipLarge
)

$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..\..')).Path
$samples = Join-Path $repo 'web\public'
New-Item -ItemType Directory -Path $OutDir -Force | Out-Null

Write-Host '1/5 拷贝现代格式与损坏样本…'
Copy-Item (Join-Path $samples 'samples-styled\styled-word.docx') (Join-Path $OutDir 'report.docx') -Force
Copy-Item (Join-Path $samples 'samples-styled\styled-excel.xlsx') (Join-Path $OutDir 'sheet.xlsx') -Force
Copy-Item (Join-Path $samples 'samples-styled\styled-ppt.pptx') (Join-Path $OutDir 'deck.pptx') -Force
Copy-Item (Join-Path $samples 'samples\smoke.docx') (Join-Path $OutDir 'smoke.docx') -Force
Copy-Item (Join-Path $samples 'samples-broken\broken-1-truncated-xml.docx') (Join-Path $OutDir 'broken-truncated.docx') -Force
Copy-Item (Join-Path $samples 'samples-broken\broken-2-malformed-xml.docx') (Join-Path $OutDir 'broken-malformed.docx') -Force
Copy-Item (Join-Path $samples 'samples-broken\broken-4-no-document.docx') (Join-Path $OutDir 'broken-no-doc.docx') -Force
Copy-Item (Join-Path $samples 'samples-broken\broken-5-corrupt-zip.docx') (Join-Path $OutDir 'broken-zip.docx') -Force
Copy-Item (Join-Path $samples 'samples-broken\broken-6-bad-relationship.docx') (Join-Path $OutDir 'broken-relationship.docx') -Force
New-Item -ItemType File -Path (Join-Path $OutDir 'empty.docx') -Force | Out-Null
Set-Content -Path (Join-Path $OutDir 'fake.docx') -Value 'plain text pretending to be a docx' -Encoding UTF8

if (-not $SkipLarge) {
    Write-Host '2/5 拷贝大文件样本（60MB PDF / 50MB docx）…'
    Copy-Item (Join-Path $samples 'samples-large\large-doc.pdf') (Join-Path $OutDir 'big.pdf') -Force
    Copy-Item (Join-Path $samples 'samples-large\large-word.docx') (Join-Path $OutDir 'large-word.docx') -Force
    Copy-Item (Join-Path $samples 'samples-large\large-excel.xlsx') (Join-Path $OutDir 'large-excel.xlsx') -Force
}

$work = Join-Path $OutDir '_work'
New-Item -ItemType Directory -Path (Join-Path $work 'src') -Force | Out-Null
New-Item -ItemType Directory -Path (Join-Path $work 'legacy') -Force | Out-Null

Write-Host '3/5 生成 6 份内容不同的 OOXML 夹具…'
python (Join-Path $PSScriptRoot 'make-fixtures.py') (Join-Path $work 'src')

Write-Host '4/5 用私有 LibreOffice Runtime 转成 doc/xls/ppt…'
$profile = 'file:///' + ((Join-Path $work 'profile') -replace '\\', '/')
foreach ($i in 1..6) {
    foreach ($pair in @(@('docx', 'doc'), @('xlsx', 'xls'), @('pptx', 'ppt'))) {
        $src = Join-Path $work ("src\distinct-$i." + $pair[0])
        & $SofficePath --headless --nologo --nodefault --norestore --convert-to $pair[1] `
            --outdir (Join-Path $work 'legacy') $src "-env:UserInstallation=$profile" 2>&1 | Out-Null
    }
}

Write-Host '5/5 归位…'
Copy-Item (Join-Path $work 'legacy\distinct-1.doc') (Join-Path $OutDir 'legacy.doc') -Force
Copy-Item (Join-Path $work 'legacy\distinct-1.xls') (Join-Path $OutDir 'legacy.xls') -Force
Copy-Item (Join-Path $work 'legacy\distinct-1.ppt') (Join-Path $OutDir 'legacy.ppt') -Force
foreach ($i in 1..6) {
    foreach ($pair in @(@('doc', 'doc'), @('xls', 'xls'), @('ppt', 'ppt'))) {
        $src = Join-Path $work ("legacy\distinct-$i." + $pair[0])
        if (Test-Path $src) {
            Copy-Item $src (Join-Path $OutDir ("concurrent-$i." + $pair[1])) -Force
        }
    }
}

Get-ChildItem $OutDir -File | Sort-Object Name |
    Select-Object Name, @{ n = 'KB'; e = { [math]::Round($_.Length / 1KB, 1) } } | Format-Table -AutoSize
