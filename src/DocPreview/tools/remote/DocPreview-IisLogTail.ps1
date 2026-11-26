<# 只看 SharePoint - 80 站点里 /docpreview 最近的 IIS 日志行（sc-status / sc-substatus / win32）。 #>
[CmdletBinding()]
param(
    [string]$Pattern = 'docpreview',
    [int]$Tail = 40,
    [string]$LogFile = 'C:\SharePointMonitoring\tools\docpreview-iislog.log'
)

$lines = New-Object System.Collections.Generic.List[string]
function Say([string]$text) { $lines.Add($text) | Out-Null; Write-Host $text }

$files = Get-ChildItem 'C:\inetpub\logs\LogFiles\W3SVC*\*.log' -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending | Select-Object -First 2
foreach ($f in $files) {
    Say ("== " + $f.FullName + " ==")
    $hits = Get-Content $f.FullName | Where-Object { $_ -match $Pattern } | Select-Object -Last $Tail
    if (-not $hits) { Say '  （无匹配）' }
    $hits | ForEach-Object { Say ("  " + $_) }
}

Say '-- 所有站点当前绑定/应用池 --'
Import-Module WebAdministration -ErrorAction SilentlyContinue
Get-WebApplication | ForEach-Object { Say ("  {0}{1} → pool={2} path={3}" -f $_.Site, $_.Path, $_.applicationPool, $_.PhysicalPath) }
Get-Website | ForEach-Object { Say ("  站点 {0} state={1} pool={2}" -f $_.Name, $_.State, $_.ApplicationPool) }

Say 'done'
$lines | Set-Content -LiteralPath $LogFile -Encoding UTF8
