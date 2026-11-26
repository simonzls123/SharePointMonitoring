<#
.SYNOPSIS
生成/更新"预览引擎冒烟测试"用的最小样本（docx / xlsx）到 web/public/samples/。

.DESCRIPTION
用于在**开发机**上验证 @silurus/ooxml（Rust/WASM）能否在浏览器里加载并渲染，
不必等农场环境。生成的是合法的最小 OOXML 包（zip + 必需部件）。
#>
[CmdletBinding()]
param([string]$OutDir = "$PSScriptRoot\..\public\samples")
$ErrorActionPreference = 'Continue'
Add-Type -AssemblyName System.IO.Compression.FileSystem
if (-not (Test-Path -LiteralPath $OutDir)) { New-Item -ItemType Directory -Path $OutDir -Force | Out-Null }

function Add-Entry($zip, [string]$name, [string]$content) {
    $e = $zip.CreateEntry($name, [IO.Compression.CompressionLevel]::Optimal)
    $s = $e.Open()
    $b = [Text.Encoding]::UTF8.GetBytes($content)
    $s.Write($b, 0, $b.Length)
    $s.Dispose()
}

function New-Docx([string]$path, [string]$text) {
    if (Test-Path -LiteralPath $path) { [IO.File]::Delete($path) }
    $zip = [IO.Compression.ZipFile]::Open($path, 'Create')
    try {
        Add-Entry $zip '[Content_Types].xml' '<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/><Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/></Types>'
        Add-Entry $zip '_rels/.rels' '<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="word/document.xml"/></Relationships>'
        Add-Entry $zip 'word/document.xml' ('<?xml version="1.0" encoding="UTF-8" standalone="yes"?><w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:body><w:p><w:r><w:t>' + [System.Security.SecurityElement]::Escape($text) + '</w:t></w:r></w:p></w:body></w:document>')
    } finally { $zip.Dispose() }
    Write-Host ("docx: {0} B" -f (Get-Item -LiteralPath $path).Length)
}

function New-Xlsx([string]$path, [string]$cell) {
    if (Test-Path -LiteralPath $path) { [IO.File]::Delete($path) }
    $zip = [IO.Compression.ZipFile]::Open($path, 'Create')
    try {
        Add-Entry $zip '[Content_Types].xml' '<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/><Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/><Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/><Override PartName="/xl/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml"/></Types>'
        Add-Entry $zip '_rels/.rels' '<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/></Relationships>'
        Add-Entry $zip 'xl/workbook.xml' '<?xml version="1.0" encoding="UTF-8" standalone="yes"?><workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><sheets><sheet name="Sheet1" sheetId="1" r:id="rId1"/></sheets></workbook>'
        Add-Entry $zip 'xl/_rels/workbook.xml.rels' '<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet1.xml"/></Relationships>'
        # 真实的 xlsx 一定带 styles.xml；OOS 引擎（@silurus/ooxml）比 SheetJS 严格，缺它会直接报 entry not found
        Add-Entry $zip 'xl/styles.xml' '<?xml version="1.0" encoding="UTF-8" standalone="yes"?><styleSheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><fonts count="1"><font><sz val="11"/><name val="Calibri"/></font></fonts><fills count="1"><fill><patternFill patternType="none"/></fill></fills><borders count="1"><border/></borders><cellStyleXfs count="1"><xf/></cellStyleXfs><cellXfs count="1"><xf/></cellXfs></styleSheet>'
        Add-Entry $zip 'xl/worksheets/sheet1.xml' ('<?xml version="1.0" encoding="UTF-8" standalone="yes"?><worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><sheetData><row r="1"><c r="A1" t="inlineStr"><is><t>' + [System.Security.SecurityElement]::Escape($cell) + '</t></is></c></row><row r="2"><c r="A2"><v>42</v></c></row></sheetData></worksheet>')
    } finally { $zip.Dispose() }
    Write-Host ("xlsx: {0} B" -f (Get-Item -LiteralPath $path).Length)
}

New-Docx (Join-Path $OutDir 'smoke.docx') '归档预览冒烟测试：中文 Word 文档 ArchTest01'
New-Xlsx (Join-Path $OutDir 'smoke.xlsx') '归档预览冒烟测试'
Write-Host 'make-smoke-samples-done'
