# Reproduce the ULS 400: POST a small uls_log batch both gzip and plain, capture status + response body
$ErrorActionPreference='Continue'
$api='http://127.0.0.1:5000/api/ingest/batch'
$token='demo-agent-token'
function New-Body([int]$n){
  $items=@()
  $g=[guid]::NewGuid().ToString('N')
  for($i=0;$i -lt $n;$i++){ $items += @{ type='uls_log'; payload=@{ serverId=9998; timestamp=(Get-Date).ToUniversalTime().ToString('o'); process='diag'; product='Diag'; category='C'; level='Unexpected'; correlationId=$g; message=('M'*300); serverName='DIAG'; occurrenceCount=1; lineKey="DIAG-$g-$i" } } }
  return (@{ batchId="DIAG-$g"; agentId='DIAG'; items=$items } | ConvertTo-Json -Depth 6 -Compress)
}
function Post-Plain($json){
  try { $r=Invoke-WebRequest -Uri $api -Method Post -Body $json -ContentType 'application/json' -Headers @{ 'X-Agent-Token'=$token } -TimeoutSec 30 -UseBasicParsing; return "OK $($r.StatusCode): $($r.Content.Substring(0,[Math]::Min(120,$r.Content.Length)))" }
  catch { $sc=$_.Exception.Response.StatusCode.value__; $body=''; try{ $s=$_.Exception.Response.GetResponseStream(); $sr=New-Object IO.StreamReader($s); $body=$sr.ReadToEnd() }catch{}; return "FAIL ${sc}: $($body.Substring(0,[Math]::Min(300,$body.Length)))" }
}
function Post-Gzip($json){
  $bytes=[Text.Encoding]::UTF8.GetBytes($json)
  $ms=New-Object IO.MemoryStream
  $gz=New-Object IO.Compression.GZipStream($ms,[IO.Compression.CompressionMode]::Compress)
  $gz.Write($bytes,0,$bytes.Length); $gz.Close()
  $gzbytes=$ms.ToArray()
  try {
    $req=[Net.HttpWebRequest]::Create($api); $req.Method='POST'; $req.ContentType='application/json'; $req.Headers.Add('Content-Encoding','gzip'); $req.Headers.Add('X-Agent-Token',$token); $req.Timeout=30000
    $rs=$req.GetRequestStream(); $rs.Write($gzbytes,0,$gzbytes.Length); $rs.Close()
    $resp=$req.GetResponse(); $sr=New-Object IO.StreamReader($resp.GetResponseStream()); $c=$sr.ReadToEnd()
    return "OK $([int]$resp.StatusCode): gz=$($gzbytes.Length)b body=$($c.Substring(0,[Math]::Min(120,$c.Length)))"
  } catch [Net.WebException] {
    $sc=if($_.Exception.Response){[int]$_.Exception.Response.StatusCode}else{0}; $body=''
    try{ $sr=New-Object IO.StreamReader($_.Exception.Response.GetResponseStream()); $body=$sr.ReadToEnd() }catch{}
    return "FAIL $sc (gz=$($gzbytes.Length)b): $($body.Substring(0,[Math]::Min(300,$body.Length)))"
  }
}
$b5=New-Body 5
Write-Host ("PLAIN 5-row : " + (Post-Plain $b5))
Write-Host ("GZIP  5-row : " + (Post-Gzip $b5))
$b500=New-Body 500
Write-Host ("GZIP  500-row: " + (Post-Gzip $b500))
