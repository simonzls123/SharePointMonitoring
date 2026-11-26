# Verifies the Archive.OnlineOpen HttpModule from the SharePoint server itself (integrated auth, no proxy).
# ASCII-only. Runs on the server via tools/Run-OnSharePoint.ps1.
param(
    # 用 IP：服务器/客户端不一定能解析农场主机名（实测主机名映射报错 67）
    [string]$Site = 'http://192.0.2.3',
    [string]$ArchivedPath = '/sites/ArchTest01/Shared%20Documents/arch-big-ArchTest01.bin',
    [string]$CenterBaseUrl = 'http://192.0.2.3:5000',
    [string]$ArchiveId = 'ARC-20260919-ONLINEOK01',
    [int]$Rounds = 3,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\onlineopen-verify.log'
)

$ErrorActionPreference = 'Continue'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}

Add-Type -AssemblyName System.Net.Http
$handler = New-Object System.Net.Http.HttpClientHandler
$handler.UseProxy = $false
$handler.UseDefaultCredentials = $true
$client = New-Object System.Net.Http.HttpClient($handler)
$url = $Site.TrimEnd('/') + $ArchivedPath

W ("target=$url  center=$CenterBaseUrl  rounds=$Rounds")
$signatures = @()
foreach ($round in 1..$Rounds) {
    $sig = New-Object System.Collections.Generic.List[string]

    # 1) GET archived document (expect 200 + archived payload + read-only headers)
    try {
        $r1 = $client.GetAsync($url).GetAwaiter().GetResult()
        $body = $r1.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult()
        $prefix = if ($body.Length -gt 0) { [System.Text.Encoding]::UTF8.GetString($body[0..([Math]::Min(31, $body.Length - 1))]) } else { '' }
        $ro = if ($r1.Headers.Contains('X-Archive-ReadOnly')) { ($r1.Headers.GetValues('X-Archive-ReadOnly') | Select-Object -First 1) } else { '-' }
        $cd = if ($null -ne $r1.Content.Headers.ContentDisposition) { $r1.Content.Headers.ContentDisposition.DispositionType } else { '-' }
        W ("round {0} GET   : HTTP {1} len={2} readOnly={3} disposition={4} prefix='{5}'" -f $round, [int]$r1.StatusCode, $body.Length, $ro, $cd, $prefix)
        $sig.Add("GET=$([int]$r1.StatusCode)|len=$($body.Length)|ro=$ro|prefix=$($prefix.Substring(0,[Math]::Min(20,$prefix.Length)))")
    } catch { W ("round $round GET failed: " + $_.Exception.Message); $sig.Add('GET=ERR') }

    # 2) HEAD
    try {
        $req = New-Object System.Net.Http.HttpRequestMessage([System.Net.Http.HttpMethod]::Head, $url)
        $r2 = $client.SendAsync($req).GetAwaiter().GetResult()
        W ("round {0} HEAD  : HTTP {1} len={2}" -f $round, [int]$r2.StatusCode, $r2.Content.Headers.ContentLength)
        $sig.Add("HEAD=$([int]$r2.StatusCode)|len=$($r2.Content.Headers.ContentLength)")
    } catch { W ("round $round HEAD failed: " + $_.Exception.Message); $sig.Add('HEAD=ERR') }

    # 3) PUT must be denied with read-only marker
    try {
        $content = New-Object System.Net.Http.StringContent('hack')
        $r3 = $client.PutAsync($url, $content).GetAwaiter().GetResult()
        $ro3 = if ($r3.Headers.Contains('X-Archive-ReadOnly')) { ($r3.Headers.GetValues('X-Archive-ReadOnly') | Select-Object -First 1) } else { '-' }
        W ("round {0} PUT   : HTTP {1} readOnly={2}" -f $round, [int]$r3.StatusCode, $ro3)
        $sig.Add("PUT=$([int]$r3.StatusCode)|ro=$ro3")
    } catch { W ("round $round PUT failed: " + $_.Exception.Message); $sig.Add('PUT=ERR') }

    # 4) OPTIONS: DAV advertised, LOCK must NOT be
    try {
        $req4 = New-Object System.Net.Http.HttpRequestMessage([System.Net.Http.HttpMethod]::Options, $url)
        $r4 = $client.SendAsync($req4).GetAwaiter().GetResult()
        $allHeaders = ($r4.Headers.ToString() + "`n" + $r4.Content.Headers.ToString())
        $dav = if ($allHeaders -match '(?im)^\s*DAV:\s*(.+)$') { $Matches[1].Trim() } else { '-' }
        $allow = if ($allHeaders -match '(?im)^\s*Allow:\s*(.+)$') { $Matches[1].Trim() } else { '-' }
        $ro4 = if ($allHeaders -match '(?im)^\s*X-Archive-ReadOnly:\s*(.+)$') { $Matches[1].Trim() } else { '-' }
        $hasLock = $allow -match 'LOCK'
        W ("round {0} OPTIONS: HTTP {1} DAV={2} Allow={3} readOnly={4} advertisesLOCK={5}" -f $round, [int]$r4.StatusCode, $dav, $allow, $ro4, $hasLock)
        $sig.Add("OPTIONS=$([int]$r4.StatusCode)|dav=$dav|lock=$hasLock|ro=$ro4")
    } catch { W ("round $round OPTIONS failed: " + $_.Exception.Message); $sig.Add('OPTIONS=ERR') }

    # 5) PROPFIND read-only properties
    try {
        $req5 = New-Object System.Net.Http.HttpRequestMessage((New-Object System.Net.Http.HttpMethod('PROPFIND')), $url)
        $r5 = $client.SendAsync($req5).GetAwaiter().GetResult()
        $body5 = $r5.Content.ReadAsStringAsync().GetAwaiter().GetResult()
        $hasLockProp = $body5 -match 'lockdiscovery'
        W ("round {0} PROPFIND: HTTP {1} len={2} hasLockProp={3}" -f $round, [int]$r5.StatusCode, $body5.Length, $hasLockProp)
        $sig.Add("PROPFIND=$([int]$r5.StatusCode)|len=$($body5.Length)")
    } catch { W ("round $round PROPFIND failed: " + $_.Exception.Message); $sig.Add('PROPFIND=ERR') }

    # 6) WebDAV 写方法矩阵：全部应 403 + 只读标记（客户端层"只读打开"的核心保证）
    foreach ($m in @('LOCK', 'UNLOCK', 'PROPPATCH', 'DELETE', 'MOVE')) {
        try {
            $reqW = New-Object System.Net.Http.HttpRequestMessage((New-Object System.Net.Http.HttpMethod($m)), $url)
            if ($m -eq 'MOVE') { $reqW.Headers.TryAddWithoutValidation('Destination', $url + '.moved') | Out-Null }
            if ($m -eq 'LOCK') { $reqW.Content = New-Object System.Net.Http.StringContent('<D:lockinfo xmlns:D="DAV:"/>') }
            $rW = $client.SendAsync($reqW).GetAwaiter().GetResult()
            $roW = if ($rW.Headers.Contains('X-Archive-ReadOnly')) { ($rW.Headers.GetValues('X-Archive-ReadOnly') | Select-Object -First 1) } else { '-' }
            W ("round {0} {1,-9}: HTTP {2} readOnly={3}" -f $round, $m, [int]$rW.StatusCode, $roW)
            $sig.Add("$m=$([int]$rW.StatusCode)|ro=$roW")
        } catch { W ("round $round $m failed: " + $_.Exception.Message); $sig.Add("$m=ERR") }
    }

    $signatures += ($sig -join ' ; ')
}

# 6) center-side open audit (should contain Allowed for GET/HEAD and DeniedWrite for PUT)
try {
    $audit = Invoke-RestMethod -Uri "$CenterBaseUrl/api/archive/open-audit?archiveId=$ArchiveId" -TimeoutSec 20
    W ("audit rows=" + $audit.count + " : " + (($audit.items | Select-Object -First 6 | ForEach-Object { "$($_.method)/$($_.result)" }) -join ', '))
} catch { W ("audit query failed: " + $_.Exception.Message) }

$distinct = @($signatures | Select-Object -Unique)
if ($distinct.Count -eq 1) { W ("verify PASS: $Rounds rounds identical -> " + $distinct[0]) }
else { W ("verify UNSTABLE: " + ($signatures -join ' || ')) }
W 'done'
