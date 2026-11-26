<# 抓最近 30 分钟的 IIS/配置相关事件（定位 500.19 的确切节）。 #>
[CmdletBinding()]
param([string]$LogFile = 'C:\SharePointMonitoring\tools\docpreview-events.log', [int]$Minutes = 30)

$lines = New-Object System.Collections.Generic.List[string]
function Say([string]$text) { $lines.Add($text) | Out-Null; Write-Host $text }

$since = (Get-Date).AddMinutes(-$Minutes)
Say "== 最近 $Minutes 分钟事件（>= $since）=="

foreach ($logName in 'Application', 'System') {
    Say "-- 日志：$logName --"
    try {
        Get-WinEvent -FilterHashtable @{ LogName = $logName; StartTime = $since } -ErrorAction SilentlyContinue |
            Where-Object { $_.ProviderName -match 'IIS|WAS|ASP|ASP.NET|Windows Process Activation' -or $_.Message -match 'docpreview|web\.config|500\.19' } |
            Select-Object -First 20 |
            ForEach-Object {
                Say ("[" + $_.TimeCreated.ToString('HH:mm:ss') + "][" + $_.ProviderName + "][" + $_.LevelDisplayName + "] " +
                     ($_.Message -replace "`r?`n", ' | ').Substring(0, [Math]::Min(600, ($_.Message -replace "`r?`n", ' | ').Length)))
            }
    } catch { Say ("  读取失败：" + $_.Exception.Message) }
}

Say '-- 应用池最近状态与失败原因 --'
Import-Module WebAdministration -ErrorAction SilentlyContinue
Get-ChildItem IIS:\AppPools | ForEach-Object {
    Say ("  {0}: state={1}" -f $_.Name, $_.State)
}

Say '-- 当前 /docpreview 子应用的 web.config 内容 --'
$wc = 'C:\WebApps\DocPreview\web.config'
if (Test-Path $wc) { Get-Content $wc -Raw | ForEach-Object { Say $_ } }

Say 'done'
$lines | Set-Content -LiteralPath $LogFile -Encoding UTF8
