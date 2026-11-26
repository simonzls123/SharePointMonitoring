# WebDAV 客户端层验证（PRD v3 R8/A14）：在服务器上把文档库映射为网络驱动器，验证"能读归档内容、写被拒"。
# ASCII-only；由 tools/Run-OnSharePoint.ps1 投送执行。
param(
    [string]$LibraryUrl = 'http://win-0hcos5to4j1/sites/ArchTest01/Shared Documents',
    [string]$ArchivedFile = 'arch-big-ArchTest01.bin',
    [string]$DriveLetter = 'Z',
    [string]$TempDir = 'C:\SharePointMonitoring\tools\webdav-verify',
    [int]$Rounds = 3,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\webdav-verify.log'
)

$ErrorActionPreference = 'Continue'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}

W ("WebDAV 客户端验证：library=$LibraryUrl file=$ArchivedFile drive=${DriveLetter}: rounds=$Rounds")
if (-not (Test-Path $TempDir)) { New-Item -ItemType Directory -Force -Path $TempDir | Out-Null }

# 1) 启动 WebClient 服务（WebDAV 重定向器）
try {
    $svc = Get-Service WebClient -ErrorAction Stop
    if ($svc.Status -ne 'Running') { Start-Service WebClient; W '已启动 WebClient 服务' }
    else { W 'WebClient 服务已在运行' }
} catch { W ("WARN: WebClient 服务不可用（WebDAV 客户端可能无法工作）：" + $_.Exception.Message) }

$target = "${DriveLetter}:"
$signatures = @()
for ($round = 1; $round -le $Rounds; $round++) {
    $sig = New-Object System.Collections.Generic.List[string]

    # 2) 映射驱动器
    & cmd.exe /c "net use $target /delete /y" 2>&1 | Out-Null
    $mapOut = & cmd.exe /c "net use $target `"$LibraryUrl`" /persistent:no" 2>&1
    $mapped = ($LASTEXITCODE -eq 0)
    W ("round {0} 映射 {1} -> {2} : {3}" -f $round, $target, $LibraryUrl, (($mapOut | Select-Object -Last 1) -replace '\s+', ' '))
    $sig.Add("map=$mapped")
    if (-not $mapped) { $signatures += ($sig -join ' ; '); continue }

    try {
        # 3) 读：把归档文件复制到本地并校验
        $dest = Join-Path $TempDir ("read-" + $ArchivedFile)
        if (Test-Path $dest) { Remove-Item -LiteralPath $dest -Force }
        $copyRead = & cmd.exe /c "copy /y `"$target\$ArchivedFile`" `"$dest`"" 2>&1
        $readOk = (Test-Path $dest)
        $len = if ($readOk) { (Get-Item -LiteralPath $dest).Length } else { 0 }
        $head = if ($readOk -and $len -gt 0) {
            $bytes = [System.IO.File]::ReadAllBytes($dest)
            [System.Text.Encoding]::UTF8.GetString($bytes[0..([Math]::Min(31, $len - 1))])
        } else { '' }
        $readText = if ($readOk) { '成功' } else { '失败' }
        W ("round {0} 读：复制={1} 大小={2} 前缀='{3}'" -f $round, $readText, $len, $head)
        $sig.Add("read=$readOk|len=$len")

        # 4) 写：向归档文件写入应被拒（403）
        $writeTest = Join-Path $TempDir 'write-probe.txt'
        Set-Content -LiteralPath $writeTest -Value 'webdav write probe' -Encoding ASCII
        $writeOut = & cmd.exe /c "copy /y `"$writeTest`" `"$target\$ArchivedFile`"" 2>&1
        $writeBlocked = ($LASTEXITCODE -ne 0)
        $writeText = if ($writeBlocked) { '被拒绝(预期)' } else { '成功(异常!)' }
        W ("round {0} 写：{1}：{2}" -f $round, $writeText, (($writeOut | Select-Object -Last 1) -replace '\s+', ' '))
        $sig.Add("writeBlocked=$writeBlocked")

        # 5) 删除：应被拒
        $delOut = & cmd.exe /c "del /f /q `"$target\\arch-mid-ArchTest01.bin`"" 2>&1
        $delBlocked = ($LASTEXITCODE -ne 0)
        $delText = if ($delBlocked) { '被拒绝(预期)' } else { '成功(异常!)' }
        W ("round {0} 删除：{1}" -f $round, $delText)
        $sig.Add("deleteBlocked=$delBlocked")
    }
    finally {
        & cmd.exe /c "net use $target /delete /y" 2>&1 | Out-Null
    }
    $signatures += ($sig -join ' ; ')
}

$distinct = @($signatures | Select-Object -Unique)
if ($distinct.Count -eq 1) { W ("验证完成：{0} 轮一致 → {1}" -f $Rounds, $distinct[0]) }
else { W ("验证不稳定：{0}" -f ($signatures -join ' || ')) }
W 'done'
