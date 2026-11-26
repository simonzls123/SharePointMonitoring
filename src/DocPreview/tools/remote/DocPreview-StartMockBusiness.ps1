<#
.SYNOPSIS
在目标机上启动"模拟业务文件接口"（联调/真机验收用），用计划任务常驻。

.NOTES
  仅用于测试环境：把 DocPreview 当作普通内网服务来验证 readUrl/writeUrl 全链路。
#>
[CmdletBinding()]
param(
    [string]$TestRoot = 'C:\WebApps\DocPreviewTest',
    [int]$Port = 5199,
    [string]$LogFile = 'C:\SharePointMonitoring\tools\docpreview-mock.log'
)

$ErrorActionPreference = 'Continue'
$lines = New-Object System.Collections.Generic.List[string]
function Say([string]$text) { $lines.Add($text) | Out-Null; Write-Host $text }

$node = (Get-Command node -ErrorAction SilentlyContinue).Source
if (-not $node) { Say '!! 目标机没有 node.exe'; Say 'done'; $lines | Set-Content $LogFile -Encoding UTF8; exit 2 }

$script = Join-Path $TestRoot 'mock-business.mjs'
$files = Join-Path $TestRoot 'files'
if (-not (Test-Path $script)) { Say "!! 找不到 $script"; Say 'done'; $lines | Set-Content $LogFile -Encoding UTF8; exit 2 }

$task = 'DocPreviewMockBusiness'
Say "== 启动模拟业务文件接口 端口 $Port =="
& schtasks /delete /tn $task /f 2>&1 | Out-Null

# schtasks 的 /tr 对带空格路径的引号要求很挑，统一改成"指向一个无引号问题的 .cmd 启动器"
$launcher = Join-Path $TestRoot 'start-mock.cmd'
$cmd = @(
    '@echo off',
    "`"$node`" `"$script`" `"$files`" $Port >> `"$TestRoot\mock.out.log`" 2>&1"
) -join "`r`n"
Set-Content -LiteralPath $launcher -Value $cmd -Encoding ASCII
Say "启动器：$launcher"
Say ((& schtasks /create /tn $task /tr $launcher /sc once /st 23:59 /ru SYSTEM /rl HIGHEST /f 2>&1 | Out-String).Trim())
Say ((& schtasks /run /tn $task 2>&1 | Out-String).Trim())

Start-Sleep -Seconds 4
$ok = $false
foreach ($i in 1..10) {
    try {
        $health = Invoke-RestMethod "http://127.0.0.1:$Port/__health" -TimeoutSec 4
        Say ("mock 健康检查：" + ($health | ConvertTo-Json -Compress))
        $ok = $true
        break
    } catch { Start-Sleep -Seconds 3 }
}
if (-not $ok) { Say '!! 模拟业务接口未就绪' }
Say 'done'
$lines | Set-Content -LiteralPath $LogFile -Encoding UTF8
