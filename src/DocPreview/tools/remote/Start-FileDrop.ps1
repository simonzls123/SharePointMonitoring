<#
.SYNOPSIS
在目标机上启动 HTTP 文件投放服务（部署/取证的快速通道），计划任务常驻。

.NOTES
  实测本机↔目标机 SMB 只有 ~0.5MB/s 且会卡死，HTTP 有 ~39MB/s。
  所以部署产物与测试截图都走这个服务传。
#>
[CmdletBinding()]
param(
    [string]$Root = 'C:\SharePointMonitoring\_drop',
    [int]$Port = 5300,
    [string]$TaskName = 'DocPreviewFileDrop',
    [string]$ScriptPath = 'C:\SharePointMonitoring\tools\filedrop.mjs',
    [string]$LogFile = 'C:\SharePointMonitoring\tools\filedrop.log'
)

$lines = New-Object System.Collections.Generic.List[string]
function Say([string]$text) { $lines.Add($text) | Out-Null; Write-Host $text }

try {
    $node = (Get-Command node -ErrorAction SilentlyContinue).Source
    if (-not $node) { throw '目标机没有 node.exe' }
    New-Item -ItemType Directory -Path $Root -Force | Out-Null

    $launcher = Join-Path 'C:\SharePointMonitoring\tools' 'start-filedrop.cmd'
    Set-Content -LiteralPath $launcher -Encoding ASCII -Value (@(
        '@echo off',
        "`"$node`" `"$ScriptPath`" `"$Root`" $Port >> `"C:\SharePointMonitoring\tools\filedrop.out.log`" 2>&1"
    ) -join "`r`n")

    & schtasks /delete /tn $TaskName /f 2>&1 | Out-Null
    Say ((& schtasks /create /tn $TaskName /tr $launcher /sc once /st 23:59 /ru SYSTEM /rl HIGHEST /f 2>&1 | Out-String).Trim())
    Say ((& schtasks /run /tn $TaskName 2>&1 | Out-String).Trim())
    Start-Sleep -Seconds 3

    $ok = $false
    foreach ($i in 1..10) {
        try {
            $h = Invoke-RestMethod "http://127.0.0.1:$Port/health" -TimeoutSec 5
            Say ("filedrop 就绪：" + ($h | ConvertTo-Json -Compress))
            $ok = $true; break
        } catch { Start-Sleep -Seconds 2 }
    }
    if (-not $ok) { Say '!! filedrop 未就绪' }
} catch {
    Say ("!! 失败：" + $_.Exception.Message)
} finally {
    Say 'done'
    $lines | Set-Content -LiteralPath $LogFile -Encoding UTF8
}
