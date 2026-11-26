<#
.SYNOPSIS
从"客户端机器"（非 SP 服务器）映射 WebDAV 网络位置，验证归档文件的只读打开语义。

.DESCRIPTION
与 tools/Drill-WebDavOpen.ps1（在 SP 服务器本地跑，用 SOM 判定落盘实况）互补：本脚本模拟**最终用户**：
  1) 启动 WebClient 服务（若被策略禁用则改用手工方式，脚本只报告）；
  2) net use 映射网络位置（显式带凭据——Web 应用关匿名后，重定向器不带令牌会 401）；
  3) 列目录（注意：PROPFIND 报的 Length 是**占位文件**大小，不是归档内容大小）；
  4) 复制归档文件到本地 → 比对 SHA256（与中心 archive_item.sha256 一致才算"读到真实内容"）；
  5) 覆盖 / 删除 → 期望被拒（只读保护）；新建普通文件 → 允许（只读保护只针对归档文档）；
  6) 断开映射。

.EXAMPLE
.\Probe-WebDavClientReadOnly.ps1 -LibraryUrl 'http://192.0.2.3/sites/IncSyncTgtSite/UploadSpeedTest' `
    -FileName 'speed-50mb.bin' -ExpectedSha256 '31d57f...' -User 'CONTOSO\svc-monitoring' -Password '***'
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$LibraryUrl,
    [Parameter(Mandatory = $true)][string]$FileName,
    [string]$ExpectedSha256 = '',
    [string]$DriveLetter = 'Z',
    [string]$User = 'CONTOSO\svc-monitoring',
    [Parameter(Mandatory = $true)][string]$Password,
    [string]$LogPath = "$env:TEMP\probe-webdav-client.log"
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}
$ok = [ordered]@{}
$svc = Get-Service -Name WebClient -ErrorAction SilentlyContinue
if ($svc -and $svc.Status -ne 'Running') { try { Start-Service -Name WebClient -ErrorAction Stop } catch { W ('启动 WebClient 失败（可能需管理员）：' + $_.Exception.Message) } }
$svc = Get-Service -Name WebClient -ErrorAction SilentlyContinue
W ("WebClient 服务：{0}" -f $(if ($svc) { $svc.Status } else { '不存在' }))

& net use "${DriveLetter}:" /delete /y 2>&1 | Out-Null
$mapOut = & net use "${DriveLetter}:" $LibraryUrl $Password "/user:$User" 2>&1
W ("net use → {0}" -f ($mapOut -join ' '))
Start-Sleep -Seconds 2

$root = "${DriveLetter}:\"
W "=== 1) 目录列表（Length 来自 PROPFIND，是占位文件大小）==="
$list = @(Get-ChildItem -LiteralPath $root -ErrorAction Continue)
foreach ($r in $list) { W ("  {0,-40} {1,12} {2}" -f $r.Name, $r.Length, $r.Attributes) }
$ok['listed'] = @($list | Where-Object { $_.Name -eq $FileName }).Count -ge 1

W "=== 2) 读取（复制到本地并比对 SHA256）==="
$local = Join-Path $env:TEMP ("webdav-" + $FileName)
if (Test-Path -LiteralPath $local) { [IO.File]::Delete($local) }
Copy-Item -LiteralPath (Join-Path $root $FileName) -Destination $local -Force -ErrorAction Continue
if (Test-Path -LiteralPath $local) {
    $len = (Get-Item -LiteralPath $local).Length
    $sha = (Get-FileHash -LiteralPath $local -Algorithm SHA256).Hash.ToLowerInvariant()
    W ("  本地副本 {0} 字节，SHA256={1}" -f $len, $sha)
    if ($ExpectedSha256) {
        $match = $sha -ieq $ExpectedSha256
        W ("  与 archive_item.sha256 比对：{0}" -f $(if ($match) { '一致 ✔（读到的是归档真实内容）' } else { "不一致 ✘（期望 $ExpectedSha256）" }))
        $ok['contentMatches'] = $match
    } else { $ok['contentMatches'] = $true }
} else { W '  复制失败（读不到内容）✘'; $ok['contentMatches'] = $false }

W "=== 3) 覆盖归档文件（期望被拒）==="
$clientSaysWriteOk = $false
try {
    [IO.File]::WriteAllText((Join-Path $root $FileName), 'tamper')   # 覆盖会截断文件，必须用 WriteAllText 才能触发真实写入
    $clientSaysWriteOk = $true
    W '  客户端未抛错（重定向器有写缓存：以服务端实况为准，见第 5 步）'
} catch { W ('  客户端被拒 ✔ — ' + $_.Exception.Message) }

W "=== 4) 删除归档文件（期望被拒）==="
$clientSaysDeleteOk = $false
try { [IO.File]::Delete((Join-Path $root $FileName)); $clientSaysDeleteOk = $true; W '  客户端未抛错（以服务端实况为准，见第 5 步）' }
catch { W ('  客户端被拒 ✔ — ' + $_.Exception.Message) }

W "=== 5) 新建普通文件（非归档路径，允许）==="
$probe = Join-Path $root 'webdav-write-probe.txt'
try { [IO.File]::WriteAllText($probe, 'probe'); W '  新建成功（正常行为）'; [IO.File]::Delete($probe) }
catch { W ('  新建被拒（也属可接受：库级只读）— ' + $_.Exception.Message) }

W "=== 5b) 服务端实况复核（WebDAV 重定向器会吞掉服务端错误码，必须重新挂载后再读）==="
& net use "${DriveLetter}:" /delete /y 2>&1 | Out-Null
Start-Sleep -Seconds 2
$mapOut2 = & net use "${DriveLetter}:" $LibraryUrl $Password "/user:$User" 2>&1
W ("  重新映射 → {0}" -f ($mapOut2 -join ' '))
Start-Sleep -Seconds 2
$still = @(Get-ChildItem -LiteralPath $root -ErrorAction SilentlyContinue | Where-Object { $_.Name -eq $FileName }).Count -ge 1
W ("  归档占位文件是否仍在服务器上：{0}" -f $still)
$local2 = Join-Path $env:TEMP ("webdav2-" + $FileName)
if (Test-Path -LiteralPath $local2) { [IO.File]::Delete($local2) }
Copy-Item -LiteralPath (Join-Path $root $FileName) -Destination $local2 -Force -ErrorAction Continue
$sha2 = if (Test-Path -LiteralPath $local2) { (Get-FileHash -LiteralPath $local2 -Algorithm SHA256).Hash.ToLowerInvariant() } else { '' }
$sameContent = $ExpectedSha256 -and ($sha2 -ieq $ExpectedSha256)
W ("  覆盖/删除尝试后重新读取：SHA256={0}（与原归档一致={1}）" -f $sha2, $sameContent)
$ok['overwriteRejected'] = $still -and $sameContent
$ok['deleteRejected'] = $still
W ("  判定：覆盖被拒={0}（客户端报成功={1}）；删除被拒={2}（客户端报成功={3}）" -f
    $ok['overwriteRejected'], $clientSaysWriteOk, $ok['deleteRejected'], $clientSaysDeleteOk)

W "=== 6) 断开映射 ==="
& net use "${DriveLetter}:" /delete /y 2>&1 | ForEach-Object { W ("  " + $_) }
$failed = @($ok.Keys | Where-Object { -not $ok[$_] })
W ("汇总：" + (($ok.Keys | ForEach-Object { "$_=$($ok[$_])" }) -join ' '))
W ("结果：" + $(if ($failed.Count -eq 0) { '客户端 WebDAV 只读打开 全部符合预期' } else { '失败项 ' + ($failed -join ', ') }))
W 'probe-webdav-client-done'
