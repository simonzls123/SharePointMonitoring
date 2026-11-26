<#
.SYNOPSIS
极简 SMTP 捕获器（本地收信，验证"预警真的会发出去"）。

.DESCRIPTION
生产上线前必须证明：预警 → 邮件通知这条链路真的能送达。
本脚本在服务器上起一个最小 SMTP 服务（TcpListener），把收到的邮件原文写到文件，
配合把"通知设置"临时指向 127.0.0.1:<Port> 即可端到端验证（不外发、不依赖真实邮箱）。

支持的最小子集（足够 System.Net.Mail.SmtpClient 走通）：
  220 问候 / EHLO|HELO → 250 / MAIL FROM → 250 / RCPT TO → 250 / DATA → 354 → 250 / QUIT → 221
不实现 AUTH（因此通知设置里不要填用户名/密码）。

.EXAMPLE
.\R-SmtpCapture.ps1 -Port 2525 -MaxMessages 3 -TimeoutSeconds 300
#>
[CmdletBinding()]
param(
    [int]$Port = 2525,
    [int]$MaxMessages = 3,
    [int]$TimeoutSeconds = 300,
    [string]$OutFile = 'C:\SharePointMonitoring\tools\smtp-capture.eml.txt',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\r-smtp-capture.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}
try { Set-Content -LiteralPath $LogPath -Value ("# smtp capture " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " port=" + $Port) -Encoding UTF8 } catch { }
try { Set-Content -LiteralPath $OutFile -Value ("# 捕获到的邮件（" + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + "）") -Encoding UTF8 } catch { }

$listener = New-Object System.Net.Sockets.TcpListener([System.Net.IPAddress]::Loopback, $Port)
try { $listener.Start() } catch { W ('!!! 无法监听 127.0.0.1:' + $Port + ' → ' + $_.Exception.Message); W 'r-smtp-capture-done'; return }
W ("监听 127.0.0.1:{0}（最多 {1} 封 / {2}s）" -f $Port, $MaxMessages, $TimeoutSeconds)

$deadline = (Get-Date).AddSeconds($TimeoutSeconds)
$captured = 0
while ($captured -lt $MaxMessages -and (Get-Date) -lt $deadline) {
    if (-not $listener.Pending()) { Start-Sleep -Milliseconds 250; continue }
    $client = $listener.AcceptTcpClient()
    $client.ReceiveTimeout = 30000
    $stream = $client.GetStream()
    $reader = New-Object System.IO.StreamReader($stream, [Text.Encoding]::ASCII)
    $writer = New-Object System.IO.StreamWriter($stream, [Text.Encoding]::ASCII)
    $writer.NewLine = "`r`n"; $writer.AutoFlush = $true
    try {
        $writer.WriteLine('220 smtp-capture ESMTP ready')
        $inData = $false
        $message = New-Object System.Text.StringBuilder
        while ($true) {
            $line = $reader.ReadLine()
            if ($null -eq $line) { break }
            if ($inData) {
                if ($line -eq '.') {
                    $inData = $false
                    $captured++
                    [void]$message.AppendLine('')
                    try {
                        Add-Content -LiteralPath $OutFile -Value ("===== 邮件 #{0} 收到于 {1} =====" -f $captured, (Get-Date -Format 'HH:mm:ss'))
                        Add-Content -LiteralPath $OutFile -Value $message.ToString()
                    } catch { }
                    W ("已捕获第 {0} 封（{1} 字符）" -f $captured, $message.Length)
                    $writer.WriteLine('250 OK queued')
                    continue
                }
                [void]$message.AppendLine($line)
                continue
            }
            $u = $line.ToUpperInvariant()
            if ($u.StartsWith('EHLO')) { $writer.WriteLine('250-smtp-capture'); $writer.WriteLine('250 SIZE 104857600') }
            elseif ($u.StartsWith('HELO')) { $writer.WriteLine('250 smtp-capture') }
            elseif ($u.StartsWith('MAIL FROM')) { $writer.WriteLine('250 OK') }
            elseif ($u.StartsWith('RCPT TO')) { $writer.WriteLine('250 OK') }
            elseif ($u.StartsWith('DATA')) { $writer.WriteLine('354 End data with <CR><LF>.<CR><LF>'); $inData = $true }
            elseif ($u.StartsWith('RSET')) { $writer.WriteLine('250 OK') }
            elseif ($u.StartsWith('NOOP')) { $writer.WriteLine('250 OK') }
            elseif ($u.StartsWith('QUIT')) { $writer.WriteLine('221 Bye'); break }
            elseif ($u.StartsWith('AUTH')) { $writer.WriteLine('504 未启用认证') }
            else { $writer.WriteLine('250 OK') }
        }
    } catch { W ('会话异常：' + $_.Exception.Message) } finally {
        try { $writer.Dispose() } catch { }
        try { $reader.Dispose() } catch { }
        try { $client.Close() } catch { }
    }
}
try { $listener.Stop() } catch { }
W ("结束：共捕获 {0} 封；原文见 {1}" -f $captured, $OutFile)
W 'r-smtp-capture-done'
