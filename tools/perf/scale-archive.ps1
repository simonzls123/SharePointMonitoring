# Large-scale archive load/functional test: generate N cold files -> scan -> loop auto-run -> archive to NAS
# Usage: scale-archive.ps1 <N>
param([int]$N = 300)
$ErrorActionPreference='Continue'
$api='http://127.0.0.1:5000'
$h = @{ 'X-User'='CONTOSO\svc-monitoring'; 'X-Role'='SystemAdmin' }
# 从脚本自身目录派生路径,避免脚本里写中文路径被 PS5.1 当 GBK 读乱
$docs = (Resolve-Path (Join-Path $PSScriptRoot '..\..\runtime\sp-sim\sites\archive\Shared Documents')).Path
$spsim = Join-Path $docs 'scale'
$folderUrl = '/sites/archive/Shared Documents/scale'
$out = Join-Path $env:TEMP 'scale-archive-result.txt'
function Log($m){ $m | Tee-Object -FilePath $out -Append; }
"== scale-archive N=$N $(Get-Date -Format o) ==" | Out-File $out -Encoding utf8

# 1) ensure auto-archive policy (AutoArchive=true -> scan yields Approved directly)
$pols = Invoke-RestMethod "$api/api/archive/policies" -Headers $h
$pol = $pols.items | Where-Object { $_.name -eq 'ScaleLoadTest' } | Select-Object -First 1
if(-not $pol){
  $body = @{ name='ScaleLoadTest'; scopeSiteUrl='https://sp.contoso.local/sites/archive'; folderPath=$folderUrl; lastModifiedDays=180; minFileSizeMb=0; includeExtensions='.dat'; requireApproval=$false; autoArchive=$true } | ConvertTo-Json
  Invoke-RestMethod "$api/api/archive/policies" -Method Post -Body $body -ContentType 'application/json' -Headers $h | Out-Null
  $pols = Invoke-RestMethod "$api/api/archive/policies" -Headers $h
  $pol = $pols.items | Where-Object { $_.name -eq 'ScaleLoadTest' } | Select-Object -First 1
}
Log ("policy id=$($pol.id)")

# 2) generate N cold files
New-Item -ItemType Directory -Path $spsim -Force | Out-Null
$old = (Get-Date).AddDays(-400)
$buf = New-Object byte[] 1024
$swGen=[System.Diagnostics.Stopwatch]::StartNew()
for($i=1;$i -le $N;$i++){
  $fp = Join-Path $spsim ("scale-{0:D6}.dat" -f $i)
  [IO.File]::WriteAllBytes($fp,$buf)
  $fi=Get-Item $fp; $fi.LastWriteTimeUtc=$old.ToUniversalTime()
}
$swGen.Stop()
Log ("generated $N files in $($swGen.Elapsed.TotalSeconds.ToString('N1'))s")

# 3) scan -> Approved
$swScan=[System.Diagnostics.Stopwatch]::StartNew()
$scan = Invoke-RestMethod "$api/api/archive/policies/$($pol.id)/scan" -Method Post -Headers $h -TimeoutSec 1800
$swScan.Stop()
Log ("scan: scanned=$($scan.scanned) created=$($scan.created) in $($swScan.Elapsed.TotalSeconds.ToString('N1'))s")

# 4) loop auto-run until nothing picked; measure archived/failed/time
$totalArch=0; $totalFail=0; $rounds=0
$swArch=[System.Diagnostics.Stopwatch]::StartNew()
while($true){
  $r = Invoke-RestMethod "$api/api/archive/auto-run" -Method Post -Headers $h -TimeoutSec 1800
  $rounds++
  $totalArch += $r.archived; $totalFail += $r.failed
  Log ("  round $rounds : picked=$($r.picked) archived=$($r.archived) failed=$($r.failed)")
  if($r.picked -eq 0){ break }
  if($rounds -gt 200){ Log "  (safety stop at 200 rounds)"; break }
}
$swArch.Stop()
$sec=$swArch.Elapsed.TotalSeconds
$rate= if($sec -gt 0){ [math]::Round($totalArch/$sec,1) } else { 0 }
$bugRate= if(($totalArch+$totalFail) -gt 0){ [math]::Round($totalFail*100.0/($totalArch+$totalFail),3) } else { 0 }
Log ("ARCHIVE TOTAL: archived=$totalArch failed=$totalFail rounds=$rounds time=$($sec.ToString('N1'))s throughput=$rate/s bug-rate=$bugRate%")
