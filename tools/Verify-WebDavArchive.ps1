<#
.SYNOPSIS
WebDAV 只读验证：映射归档目录，逐个把归档文件读出来，与中心归档正文比 SHA256。

.DESCRIPTION
用户诉求原话："用户使用 WebDAV 访问该目录，可以看到快捷方式，双击使用 office 打开"。
要成立必须满足两件事，本脚本逐条验证：
  1) **读出来的必须是归档正文**（而不是几百字节的占位存根）——否则 Office 双击只会报"文件损坏"；
  2) **写入必须被拒绝**（归档只读），新建文件/以读写方式打开已有归档文件都要失败。

.EXAMPLE
.\tools\Verify-WebDavArchive.ps1 -LibraryUrl 'http://192.0.2.4/sites/CodexArchive/Shared Documents/agent2-r1' `
    -Items @('real-word-small.docx=ARC-20260922-c57b57eaff','real-sheet.xlsx=ARC-20260922-181162e599')
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$LibraryUrl,
    [Parameter(Mandatory = $true)][string[]]$Items,
    [string]$DriveLetter = 'Y',
    [string]$User = 'CONTOSO\svc-monitoring',
    [string]$Password = $env:ARCHIVE_REMOTE_PASSWORD,
    [string]$CenterBase = 'http://192.0.2.3:5000',
    [switch]$SkipWriteTest,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\verify-webdav.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    Write-Host $m
    try {
        $dir = Split-Path -Parent $LogPath
        if ($dir -and -not (Test-Path -LiteralPath $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
        Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8
    } catch { }
}
Set-Content -LiteralPath $LogPath -Value ("# WebDAV 验证 " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8
function Sha([byte[]]$b) { (([BitConverter]::ToString(([Security.Cryptography.SHA256]::Create().ComputeHash($b)))).Replace('-','')).ToLowerInvariant() }
function CenterHeaders { @{ 'X-User' = 'CONTOSO\svc-monitoring'; 'X-Role' = 'SystemAdmin' } }

if ([string]::IsNullOrWhiteSpace($Password)) { W '!!! 缺少密码（env ARCHIVE_REMOTE_PASSWORD）'; W 'verify-webdav-done'; exit 2 }

# 注意：net use 的设备名必须写 `Y:`（不带反斜杠），带 `Y:\` 会直接报 "The syntax of this command is"。
$dev = $DriveLetter + ':'
$root = $dev + '\'
W ("映射 " + $dev + " -> " + $LibraryUrl)
& net use $dev /delete 2>&1 | Out-Null
$o = & net use $dev $LibraryUrl /user:$User $Password 2>&1
W ("  " + ($o -join ' | '))
Start-Sleep -Seconds 2

$pass = 0; $fail = 0
foreach ($item in $Items) {
    $parts = $item -split '=', 2
    $fileName = $parts[0].Trim()
    $archiveId = if ($parts.Count -gt 1) { $parts[1].Trim() } else { '' }
    $davPath = Join-Path $root $fileName
    W ''
    W ("文件: " + $fileName)
    $tmp = Join-Path $env:TEMP ('davread-' + [guid]::NewGuid().ToString('N'))
    try {
        Copy-Item -LiteralPath $davPath -Destination $tmp -Force -ErrorAction Stop
    } catch {
        W ("  读取失败（WebDAV 客户端）：" + $_.Exception.Message); $fail++; continue
    }
    $davBytes = [IO.File]::ReadAllBytes($tmp)
    Remove-Item -LiteralPath $tmp -Force -ErrorAction SilentlyContinue
    W ("  WebDAV 读到 {0:n0} 字节" -f $davBytes.Length)
    $davSha = Sha $davBytes

    if ($archiveId) {
        try {
            $resp = Invoke-WebRequest -Uri ("$CenterBase/api/archive/open/$archiveId/$fileName") -Headers (CenterHeaders) -UseBasicParsing -TimeoutSec 300
            $cBytes = $resp.Content
            $cSha = Sha $cBytes
            W ("  中心归档正文 {0:n0} 字节" -f $cBytes.Length)
            if ($davSha -eq $cSha) {
                W '  ★ WebDAV 读到的就是归档正文（只读代理生效，Office 双击可打开）'; $pass++
            } elseif ($davBytes.Length -lt 4096) {
                W '  ✘ WebDAV 读到的是几百字节的占位存根 —— Office 双击会报"文件损坏/需要修复"，只读代理没生效'; $fail++
            } else {
                W ("  ✘ 字节不一致：WebDAV sha={0} 中心 sha={1}" -f $davSha.Substring(0,16), $cSha.Substring(0,16)); $fail++
            }
        } catch {
            W ("  ! 取中心正文失败：" + $_.Exception.Message)
            if ($davBytes.Length -lt 4096) { W '  ✘ WebDAV 读到的是占位存根'; $fail++ } else { W '  ? 无法判定（中心不可用）'; $fail++ }
        }
    } else {
        W ("  sha256=" + $davSha.Substring(0,16))
    }
}

if (-not $SkipWriteTest) {
    W ''
    W '=== 写测试（归档必须只读）==='
    $newFile = Join-Path $root 'dav-write-probe.tmp'
    try {
        Set-Content -LiteralPath $newFile -Value 'probe' -ErrorAction Stop
        W '  ✘ 新建文件成功了（应当被拒绝）'; $fail++
    } catch { W ('  OK 新建被拒：' + $_.Exception.Message); $pass++ }
    Remove-Item -LiteralPath $newFile -Force -ErrorAction SilentlyContinue
    if ($Items.Count -gt 0) {
        $first = ($Items[0] -split '=')[0].Trim()
        $existing = Join-Path $root $first
        try {
            $fs = [IO.File]::Open($existing, [IO.FileMode]::Open, [IO.FileAccess]::ReadWrite)
            $fs.Close()
            W '  ✘ 以读写方式打开成功（应当被拒绝）'; $fail++
        } catch { W ('  OK 读写打开被拒：' + $_.Exception.Message); $pass++ }
    }
}

W ''
W ("结果：通过 {0} 项，失败 {1} 项" -f $pass, $fail)
& net use $dev /delete 2>&1 | Out-Null
W 'verify-webdav-done'
