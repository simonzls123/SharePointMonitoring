param([string]$LogPath='C:\SharePointMonitoring\tools\gen-audit-dl.log')
$ErrorActionPreference='Continue'
function W([string]$m){ Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch {} }
Add-Type -AssemblyName System.Net.Http
$h = New-Object System.Net.Http.HttpClientHandler
$h.UseProxy=$false
# 凭据从环境变量取（不落仓库）：$env:ARCHIVE_REMOTE_USER / $env:ARCHIVE_REMOTE_PASSWORD
$h.Credentials = New-Object System.Net.NetworkCredential(
    $(if ($env:ARCHIVE_REMOTE_USER) { ($env:ARCHIVE_REMOTE_USER -split '\\')[-1] } else { 'administrator' }),
    $env:ARCHIVE_REMOTE_PASSWORD,
    $(if ($env:ARCHIVE_REMOTE_USER -match '\\') { ($env:ARCHIVE_REMOTE_USER -split '\\')[0] } else { 'insight' }))
$c = New-Object System.Net.Http.HttpClient($h)
$url = 'http://win-0hcos5to4j1/_layouts/15/download.aspx?SourceUrl=%2Fsites%2FArchTest01%2FFormServerTemplates%2Faudit-probe.txt'
1..3 | ForEach-Object {
  $r = $c.GetAsync($url).GetAwaiter().GetResult()
  W ("第 {0} 次 download.aspx: HTTP {1}" -f $_, [int]$r.StatusCode)
  Start-Sleep -Milliseconds 800
}
Start-Sleep -Seconds 6
Add-PSSnapin Microsoft.SharePoint.PowerShell -ErrorAction SilentlyContinue
$site = New-Object Microsoft.SharePoint.SPSite('http://win-0hcos5to4j1/sites/ArchTest01')
$q = New-Object Microsoft.SharePoint.SPAuditQuery($site)
$q.SetRangeStart((Get-Date).AddMinutes(-20)); $q.SetRangeEnd((Get-Date).AddMinutes(1))
$n=0
foreach($e in $site.Audit.GetEntries($q)){ if($n++ -ge 10){break}; $login=''; try{$login=$site.RootWeb.AllUsers.GetByID($e.UserId).LoginName}catch{$login='(?)'}; W ("  {0} | {1} | {2} | {3}" -f $e.Occurred.ToString('HH:mm:ss'),$e.Event,$login,$e.DocLocation) }
W ("条目数显示 " + $n)
$site.Dispose()
$exe='C:\SharePointMonitoring\CollectorSom\Access.Collector.exe'
$cfg='C:\SharePointMonitoring\CollectorSom\accesscollector.config.json'
if (Test-Path $exe) { foreach($l in (& $exe --console --once --config $cfg 2>&1)) { W ("  " + $l) } }
W 'done'
