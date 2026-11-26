<#
.SYNOPSIS
只读：在目标机上用 Windows PowerShell 5.1 解析指定脚本并打印解析错误（定位"0.3 秒退出、日志为空"这类问题）。
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$ScriptPath,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\diag-script-parse.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# parse check " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " psver=" + $PSVersionTable.PSVersion) -Encoding UTF8
W ('PS 版本: ' + $PSVersionTable.PSVersion)
W ('目标: ' + $ScriptPath)
$err = $null
$null = [System.Management.Automation.Language.Parser]::ParseFile($ScriptPath, [ref]$null, [ref]$err)
if ($err -and $err.Count -gt 0) {
    foreach ($e in $err) { W ('行 ' + $e.Extent.StartLineNumber + ' 列 ' + $e.Extent.StartColumnNumber + '：' + $e.Message) }
} else { W '解析通过' }
W 'diag-script-parse-done'
