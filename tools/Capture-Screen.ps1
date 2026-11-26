<#
.SYNOPSIS
把当前主屏截图存成 PNG（用于"关键点截图"证据；本机 Windows 会话可见时可用）。
.EXAMPLE
.\Capture-Screen.ps1 -OutFile C:\temp\shot.png
#>
[CmdletBinding()]
param([Parameter(Mandatory = $true)][string]$OutFile)
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing
$bounds = [System.Windows.Forms.SystemInformation]::VirtualScreen
$bmp = New-Object System.Drawing.Bitmap $bounds.Width, $bounds.Height
$g = [System.Drawing.Graphics]::FromImage($bmp)
try {
    $g.CopyFromScreen($bounds.X, $bounds.Y, 0, 0, $bmp.Size)
    $dir = Split-Path -Parent $OutFile
    if ($dir -and -not (Test-Path -LiteralPath $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
    $bmp.Save($OutFile, [System.Drawing.Imaging.ImageFormat]::Png)
    Write-Host ("已保存截图 {0}（{1}x{2}）" -f $OutFile, $bounds.Width, $bounds.Height)
} finally { $g.Dispose(); $bmp.Dispose() }
