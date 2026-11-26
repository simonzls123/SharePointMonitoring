param(
  [Parameter(Mandatory=$true)][string]$LocalFile,
  [Parameter(Mandatory=$true)][string]$SpUrl
)
$h = New-Object System.Net.Http.HttpClientHandler
$h.Credentials = New-Object System.Net.NetworkCredential('administrator','REPLACE_WITH_SECRET','INSIGHT')
$h.PreAuthenticate = $true
$c = New-Object System.Net.Http.HttpClient($h); $c.Timeout=[TimeSpan]::FromSeconds(120)
$bytes = [System.IO.File]::ReadAllBytes($LocalFile)
$content = New-Object System.Net.Http.ByteArrayContent($bytes, 0, $bytes.Length)
$content.Headers.ContentType = [System.Net.Http.Headers.MediaTypeHeaderValue]::Parse('application/vnd.openxmlformats-officedocument.wordprocessingml.document')
$req = New-Object System.Net.Http.HttpRequestMessage((New-Object System.Net.Http.HttpMethod('PUT')), $SpUrl)
$req.Content = $content
try {
  $r = $c.SendAsync($req).Result
  "PUT → HTTP $([int]$r.StatusCode)"
} catch { "PUT ERR: $($_.Exception.Message)" }
