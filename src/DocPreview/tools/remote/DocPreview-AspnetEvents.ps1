<# 读 ANCM（IIS AspNetCore Module V2）与 WAS 的事件，定位 in-process 启动失败原因。 #>
[CmdletBinding()]
param([string]$LogFile = 'C:\SharePointMonitoring\tools\docpreview-ancm.log', [int]$Minutes = 40)

$lines = New-Object System.Collections.Generic.List[string]
function Say([string]$text) { $lines.Add($text) | Out-Null; Write-Host $text }

$since = (Get-Date).AddMinutes(-$Minutes)
Say "== ANCM / WAS 事件（>= $since）=="

$providers = @('IIS AspNetCore Module V2', 'IIS AspNetCore Module', 'Microsoft-Windows-IIS-W3SVC-WP', 'Microsoft-Windows-WAS')
foreach ($p in $providers) {
    try {
        $evts = Get-WinEvent -FilterHashtable @{ LogName = 'Application'; ProviderName = $p; StartTime = $since } -ErrorAction SilentlyContinue
        Say "-- $p ：$($evts.Count) 条 --"
        $evts | Select-Object -First 8 | ForEach-Object {
            Say ("  [" + $_.TimeCreated.ToString('HH:mm:ss') + "][" + $_.LevelDisplayName + "] " + ($_.Message -replace "`r?`n", ' | '))
        }
    } catch { Say "  $p ：读取失败 $($_.Exception.Message)" }
}

Say '-- 全量兜底：最近 40 分钟 Application 日志里含 docpreview/ANCM 关键字的条目 --'
try {
    Get-WinEvent -FilterHashtable @{ LogName = 'Application'; StartTime = $since } -ErrorAction SilentlyContinue |
        Where-Object { $_.Message -match 'docpreview|AspNetCore|ANCM|in-process|InProcess|500\.3|502\.5' } |
        Select-Object -First 12 |
        ForEach-Object {
            Say ("  [" + $_.TimeCreated.ToString('HH:mm:ss') + "][" + $_.ProviderName + "] " + (($_.Message -replace "`r?`n", ' | ').Substring(0, [Math]::Min(500, $_.Message.Length))))
        }
} catch { Say ("  兜底读取失败：" + $_.Exception.Message) }

Say '-- 子应用 web.config --'
Get-Content 'C:\WebApps\DocPreview\web.config' -Raw | ForEach-Object { Say $_ }

Say '-- 应用池关键属性 --'
Import-Module WebAdministration -ErrorAction SilentlyContinue
$pool = Get-Item "IIS:\AppPools\DocPreviewPool" -ErrorAction SilentlyContinue
if ($pool) {
    Say ("  managedRuntimeVersion='" + $pool.managedRuntimeVersion + "' pipeline=" + $pool.managedPipelineMode +
         " enable32Bit=" + $pool.enable32BitAppOnWin64 + " identity=" + $pool.processModel.identityType + " state=" + $pool.State)
}

Say '-- 部署目录关键文件 --'
foreach ($f in 'DocPreview.exe', 'DocPreview.dll', 'DocPreview.runtimeconfig.json', 'appsettings.json', 'wwwroot\viewer.html') {
    $p = Join-Path 'C:\WebApps\DocPreview' $f
    Say ("  {0,-32} {1}" -f $f, (Test-Path $p))
}

Say 'done'
$lines | Set-Content -LiteralPath $LogFile -Encoding UTF8
