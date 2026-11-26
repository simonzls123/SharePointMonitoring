<#
.SYNOPSIS
Minimal SMTP sink (ASCII only) used to verify the center really sends alert mails.

.DESCRIPTION
The center host has no Python, so this is a tiny TcpListener SMTP server:
  220 greeting -> 250 to EHLO/HELO/MAIL/RCPT -> 354 to DATA -> collect until CRLF.CRLF -> 250 -> 221 on QUIT.
It writes every received message to -InboxFile and a one-line status to -StatusFile, then exits.

Use it to prove the notification pipeline end-to-end on a lab center:
  Start-SmtpSink.ps1 -Port 2525 -WaitSeconds 180
  (then configure notification settings -> host 127.0.0.1, port 2525, ssl off -> POST /api/notification/test)
#>
[CmdletBinding()]
param(
    [int]$Port = 2525,
    [int]$WaitSeconds = 180,
    [int]$MaxMessages = 3,
    [string]$InboxFile = 'C:\SharePointMonitoring\tools\smtp-inbox.txt',
    [string]$StatusFile = 'C:\SharePointMonitoring\tools\smtp-sink-status.txt'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Add-Content -LiteralPath $StatusFile -Value ("[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m) -Encoding UTF8 }

Set-Content -LiteralPath $StatusFile -Value ("# smtp sink {0} port={1}" -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $Port) -Encoding UTF8
Set-Content -LiteralPath $InboxFile -Value ("# mails received {0}" -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8

$listener = New-Object System.Net.Sockets.TcpListener([System.Net.IPAddress]::Loopback, $Port)
try { $listener.Start() } catch { W ("listen failed: " + $_.Exception.Message); exit 1 }
W ("listening on 127.0.0.1:{0}" -f $Port)

$deadline = (Get-Date).AddSeconds($WaitSeconds)
$received = 0
while ((Get-Date) -lt $deadline -and $received -lt $MaxMessages) {
    if (-not $listener.Pending()) { Start-Sleep -Milliseconds 200; continue }
    $client = $listener.AcceptTcpClient()
    $stream = $client.GetStream()
    $reader = New-Object System.IO.StreamReader($stream, [System.Text.Encoding]::ASCII)
    $writer = New-Object System.IO.StreamWriter($stream, [System.Text.Encoding]::ASCII)
    $writer.NewLine = "`r`n"; $writer.AutoFlush = $true
    $writer.WriteLine("220 lab-smtp-sink ESMTP")
    $inData = $false
    $msg = New-Object System.Text.StringBuilder
    $line = $reader.ReadLine()
    while ($null -ne $line) {
        if ($inData) {
            if ($line -eq '.') { $inData = $false; $writer.WriteLine('250 OK queued'); $received++; continue }
            [void]$msg.AppendLine($line)
        } else {
            $u = $line.ToUpperInvariant()
            if ($u.StartsWith('EHLO') -or $u.StartsWith('HELO')) { $writer.WriteLine('250 lab-smtp-sink') }
            elseif ($u.StartsWith('MAIL FROM') -or $u.StartsWith('RCPT TO')) { $writer.WriteLine('250 OK') }
            elseif ($u.StartsWith('DATA')) { $writer.WriteLine('354 End data with <CR><LF>.<CR><LF>'); $inData = $true }
            elseif ($u.StartsWith('QUIT')) { $writer.WriteLine('221 Bye'); break }
            elseif ($u.StartsWith('RSET') -or $u.StartsWith('NOOP')) { $writer.WriteLine('250 OK') }
            else { $writer.WriteLine('250 OK') }
        }
        $line = $reader.ReadLine()
    }
    Add-Content -LiteralPath $InboxFile -Value ("`r`n===== MAIL #{0} at {1} =====" -f $received, (Get-Date -Format 'HH:mm:ss')) -Encoding UTF8
    Add-Content -LiteralPath $InboxFile -Value $msg.ToString() -Encoding UTF8
    W ("mail #{0} captured ({1} chars)" -f $received, $msg.Length)
    $writer.Dispose(); $reader.Dispose(); $stream.Dispose(); $client.Close()
}
$listener.Stop()
W ("done, received={0}" -f $received)
