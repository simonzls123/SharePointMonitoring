# Multi-site / multi-library large-scale archive test:
# distribute N cold files across several site collections AND document libraries, then archive all.
# Usage: scale-archive-multi.ps1 <N>
param([int]$N = 150)
$ErrorActionPreference='Continue'
$api='http://127.0.0.1:5000'
$h = @{ 'X-User'='CONTOSO\svc-monitoring'; 'X-Role'='SystemAdmin' }
$spsimRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..\runtime\sp-sim')).Path
$out = Join-Path $env:TEMP 'scale-archive-multi-result.txt'
function Log($m){ $m | Tee-Object -FilePath $out -Append }
"== scale-archive-multi N=$N $(Get-Date -Format o) ==" | Out-File $out -Encoding utf8

# 5 site collections x 3 libraries = 15 (site,library) combos
$sites = 'PWA','sss','finance','projectA','hr'
$libs  = 'Shared Documents','Documents','Reports'
$combos = @()
foreach($s in $sites){ foreach($l in $libs){ $combos += @{ site=$s; lib=$l; scope="https://sp.contoso.local/sites/$s"; folder="/sites/$s/$l" } } }
$per = [math]::Ceiling($N / $combos.Count)
Log ("combos=$($combos.Count) (5 sites x 3 libs), per-combo=$per files")

$old = (Get-Date).AddDays(-400); $buf = New-Object byte[] 1024; $gid=0
foreach($c in $combos){
  $name = "ScaleM_$($c.site)_$(($c.lib) -replace ' ','')"
  # create policy if absent (AutoArchive -> scan yields Approved)
  $pols = Invoke-RestMethod "$api/api/archive/policies" -Headers $h
  if(-not ($pols.items | Where-Object { $_.name -eq $name })){
    $body = @{ name=$name; scopeSiteUrl=$c.scope; folderPath=$c.folder; lastModifiedDays=180; minFileSizeMb=0; includeExtensions='.dat'; requireApproval=$false; autoArchive=$true } | ConvertTo-Json
    Invoke-RestMethod "$api/api/archive/policies" -Method Post -Body $body -ContentType 'application/json' -Headers $h | Out-Null
  }
  # generate files at sp-sim/<folder>
  $dir = Join-Path $spsimRoot ("sites\" + $c.site + "\" + $c.lib)
  New-Item -ItemType Directory -Path $dir -Force | Out-Null
  for($i=1;$i -le $per;$i++){ $gid++; $fp=Join-Path $dir ("m-{0:D6}.dat" -f $gid); [IO.File]::WriteAllBytes($fp,$buf); (Get-Item $fp).LastWriteTimeUtc=$old.ToUniversalTime() }
}
Log ("generated ~$gid files across $($combos.Count) site/library folders")

# scan each ScaleM_ policy
$pols = Invoke-RestMethod "$api/api/archive/policies" -Headers $h
$scTot=0
foreach($p in ($pols.items | Where-Object { $_.name -like 'ScaleM_*' })){
  $sc = Invoke-RestMethod "$api/api/archive/policies/$($p.id)/scan" -Method Post -Headers $h -TimeoutSec 600
  $scTot += $sc.created
}
Log ("scanned: created=$scTot Approved items across all ScaleM_ policies")

# auto-run loop archives ALL auto-archive policies' Approved items
$tA=0;$tF=0;$r=0; $sw=[System.Diagnostics.Stopwatch]::StartNew()
while($true){
  $rr = Invoke-RestMethod "$api/api/archive/auto-run" -Method Post -Headers $h -TimeoutSec 1800
  $r++; $tA+=$rr.archived; $tF+=$rr.failed
  Log ("  round ${r}: picked=$($rr.picked) archived=$($rr.archived) failed=$($rr.failed)")
  if($rr.picked -eq 0){ break }
  if($r -gt 300){ break }
}
$sw.Stop(); $sec=$sw.Elapsed.TotalSeconds
$rate= if($sec -gt 0){ [math]::Round($tA/$sec,1) } else { 0 }
$bug= if(($tA+$tF) -gt 0){ [math]::Round($tF*100.0/($tA+$tF),3) } else { 0 }
Log ("ARCHIVE TOTAL (multi): archived=$tA failed=$tF time=$($sec.ToString('N1'))s throughput=${rate}/s bug-rate=${bug}%")
