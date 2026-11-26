<# 目标机上回收 DocPreview 的 IIS 站点与应用池，并等 /health。 #>
[CmdletBinding()]
param(
    [string]$SiteName = 'DocPreview',
    [string]$AppPoolName = 'DocPreviewPool',
    [int]$Port = 8080,
    [string]$LogFile = 'C:\SharePointMonitoring\tools\docpreview-recycle.log',
    [switch]$Stop
)

$lines = New-Object System.Collections.Generic.List[string]
function Say([string]$text) { $lines.Add($text) | Out-Null; Write-Host $text }

try {
    Import-Module WebAdministration -ErrorAction Stop
    if ($Stop) {
        # **部署前必须停**：in-process 托管时应用的 DLL/EXE 被 w3wp 锁住，不停站点就覆盖不了文件
        Say "== 停止站点 $SiteName（释放文件占用）$(Get-Date -Format 'HH:mm:ss') =="
        Stop-Website -Name $SiteName -ErrorAction SilentlyContinue
        Stop-WebAppPool -Name $AppPoolName -ErrorAction SilentlyContinue
        Start-Sleep -Seconds 3
        $state = (Get-Item "IIS:\AppPools\$AppPoolName" -ErrorAction SilentlyContinue).State
        Say ("应用池状态：" + $state)
        Say 'done'
        $lines | Set-Content -LiteralPath $LogFile -Encoding UTF8
        exit 0
    }

    Say "== 启动站点 $SiteName $(Get-Date -Format 'HH:mm:ss') =="
    Start-WebAppPool -Name $AppPoolName -ErrorAction SilentlyContinue
    Stop-Website -Name $SiteName -ErrorAction SilentlyContinue
    Restart-WebAppPool -Name $AppPoolName -ErrorAction SilentlyContinue
    Start-Sleep -Seconds 2
    Start-Website -Name $SiteName
    Start-Sleep -Seconds 6

    $ok = $false
    foreach ($i in 1..20) {
        try {
            $health = Invoke-RestMethod "http://127.0.0.1:$Port/health" -TimeoutSec 6
            Say ("conversion.enabled=" + $health.conversion.enabled + " version=" + $health.conversion.version)
            Say ($health | ConvertTo-Json -Depth 4 -Compress)
            $ok = $true
            break
        } catch { Start-Sleep -Seconds 3 }
    }
    if (-not $ok) { Say '!! /health 未就绪' }
} catch {
    Say ("!! 失败：" + $_.Exception.Message)
} finally {
    Say 'done'
    $lines | Set-Content -LiteralPath $LogFile -Encoding UTF8
}
