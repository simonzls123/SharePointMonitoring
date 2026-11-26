<#
.SYNOPSIS
PRD v3 A14 现场演练：映射网络位置（WebDAV 重定向器）打开归档文件并读到真实内容，写入返回只读错误。

.DESCRIPTION
在 SharePoint 服务器本地执行（需要 WebDAV 重定向器/WebClient；-Enable 会自动安装该 Windows 客户端功能）：
  1) 安装 WebDAV-Redirector + 启动 WebClient（仅 -Enable 时）；
  2) `net use Z: <库 URL>` 映射网络位置；
  3) 列出目录、把归档占位文件复制到本地并比对 SHA256（与中心 archive_item.sha256 一致）；
  4) 尝试写入新文件与覆盖归档文件 → 期望只读错误；
  5) 断开映射。

.EXAMPLE
.\Drill-WebDavOpen.ps1 -Enable -LibraryUrl 'http://win-0hcos5to4j1/sites/ArchTest01/Shared Documents' `
    -FileName 'arch-big-ArchTest01.bin' -ExpectedSha256 '353984cf...'
#>
[CmdletBinding()]
param(
    # 注意：映射端必须能解析该主机名。现场 `win-0hcos5to4j1` 在本机/客户端解析不到（OPTIONS 直接连不上 → net use 报 67），
    # 用 IP 形式可以正常映射（实测 3 个目录项）；生产给用户映射时应使用其能解析的 URL（IP 或 DNS 名）。
    [string]$LibraryUrl = 'http://192.0.2.3/sites/ArchTest01/Shared Documents',
    [string]$FileName = 'arch-big-ArchTest01.bin',
    # SOM 侧校验用的站点 URL 与文档服务器相对路径（默认沿用 ArchTest01 演练；大站点演练需显式传入）
    [string]$SiteUrl = 'http://win-0hcos5to4j1/sites/ArchTest01',
    [string]$ItemServerRelativeUrl = '',
    [string]$ExpectedSha256 = '',
    [string]$DriveLetter = 'Z',
    [string]$User = 'CONTOSO\svc-monitoring',
    [string]$Password = $env:ARCHIVE_REMOTE_PASSWORD,
    [switch]$Enable,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\drill-webdav.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}
function Get-FileState([string]$serverRelativeUrl) {
    # 用 SOM 直接读服务器端真实字节：绕过 HTTP/WebDAV 客户端缓存，判定"写入到底有没有落盘"
    try {
        Add-PSSnapin Microsoft.SharePoint.PowerShell -ErrorAction SilentlyContinue
        $site = New-Object Microsoft.SharePoint.SPSite($SiteUrl)
        try {
            $web = $site.OpenWeb()
            try {
                $f = $web.GetFile($serverRelativeUrl)
                if (-not $f.Exists) { return $null }
                $bytes = $f.OpenBinary()
                $sha = (Get-FileHash -InputStream (New-Object IO.MemoryStream(, $bytes)) -Algorithm SHA256).Hash
                return [pscustomobject]@{ Length = $f.Length; Sha256 = $sha }
            } finally { $web.Dispose() }
        } finally { $site.Dispose() }
    } catch { W ("SOM 读取失败：" + $_.Exception.Message); return $null }
}
$ok = [ordered]@{}
# SOM 校验路径：未显式给出时，从 LibraryUrl 的路径部分 + FileName 推导（/sites/xxx/Folder/file.bin）
if (-not $ItemServerRelativeUrl) {
    $libPath = ([uri]$LibraryUrl).AbsolutePath.TrimEnd('/')
    $ItemServerRelativeUrl = ($libPath + '/' + $FileName)
}
W ("SOM 校验路径：{0}（站点 {1}）" -f $ItemServerRelativeUrl, $SiteUrl)

W "=== 0) 前置：WebDAV 重定向器 ==="
$feat = Get-WindowsFeature -Name WebDAV-Redirector -ErrorAction SilentlyContinue
if ($feat -and -not $feat.Installed) {
    if ($Enable) {
        W "安装 WebDAV-Redirector …"
        $r = Install-WindowsFeature -Name WebDAV-Redirector -ErrorAction Continue
        W ("Install-WindowsFeature Success={0} RestartNeeded={1}" -f $r.Success, $r.RestartNeeded)
    } else { W "未安装且未指定 -Enable：跳过（只做诊断）" }
}
$svc = Get-Service -Name WebClient -ErrorAction SilentlyContinue
if (-not $svc -and $Enable) {
    Set-Service -Name WebClient -StartupType Automatic -ErrorAction Continue
    $svc = Get-Service -Name WebClient -ErrorAction SilentlyContinue
}
if ($svc -and $svc.Status -ne 'Running' -and $Enable) { Start-Service -Name WebClient -ErrorAction Continue }
$svc = Get-Service -Name WebClient -ErrorAction SilentlyContinue
W ("WebClient 服务：{0}" -f $(if ($svc) { $svc.Status } else { '不存在' }))
$ok['webclientRunning'] = ($svc -and $svc.Status -eq 'Running')

W "=== 1) 映射网络位置 ==="
# 清掉 WebClient 的内容缓存：刚改完模块/认证后，重定向器可能仍把上一次的占位内容缓存着（实测读到 469 字节 = 占位）
try { Restart-Service WebClient -Force -ErrorAction Stop; Start-Sleep -Seconds 3; W "已重启 WebClient（清缓存）" } catch { W ("重启 WebClient 失败：" + $_.Exception.Message) }
& net use "${DriveLetter}:" /delete /y 2>&1 | Out-Null
    $mapArgs = @("${DriveLetter}:", $LibraryUrl)
    # 必须显式带凭据：Web 应用区域允许匿名时，重定向器不会主动带 Windows 令牌，
    # 请求以匿名到达 → 归档内容按设计返回 401（现场实测）。显式 /user 可让重定向器带上身份。
    if ($Password) { $mapArgs += @($Password, "/user:$User") }
$mapOut = & net use @mapArgs 2>&1
W ("net use → {0}" -f ($mapOut -join ' '))
Start-Sleep -Seconds 3
$mapped = Test-Path "${DriveLetter}:\"
W ("映射可用：{0}" -f $mapped)
$ok['mapped'] = $mapped

if ($mapped) {
    W "=== 2) 列目录（含归档占位）==="
    $list = Get-ChildItem "${DriveLetter}:\" -ErrorAction Continue |
        Select-Object Name, Length, @{n = 'Attr'; e = { $_.Attributes } }
    foreach ($row in $list) { W ("  {0,-40} {1,10} {2}" -f $row.Name, $row.Length, $row.Attr) }
    $found = @($list | Where-Object { $_.Name -eq $FileName }).Count -ge 1
    W ("归档占位文件在目录中可见：{0}" -f $found)
    $ok['fileVisible'] = $found

    W "=== 3) 打开（复制）归档文件并比对 SHA256 ==="
    $local = Join-Path $env:TEMP ("a14-" + $FileName)
    Copy-Item -LiteralPath "${DriveLetter}:\$FileName" -Destination $local -Force -ErrorAction Continue
    if (Test-Path -LiteralPath $local) {
        $len = (Get-Item -LiteralPath $local).Length
        $sha = (Get-FileHash -LiteralPath $local -Algorithm SHA256).Hash
        W ("本地副本：{0} 字节，SHA256={1}" -f $len, $sha)
        if ($ExpectedSha256) {
            $match = ($sha -ieq $ExpectedSha256)
            W ("与中心 archive_item.sha256 比对：{0}" -f $(if ($match) { '一致 ✔（读到的是归档真实内容）' } else { "不一致 ✘（期望 $ExpectedSha256）" }))
            $ok['contentMatches'] = $match
        } else { $ok['contentMatches'] = $true }
        Remove-Item -LiteralPath $local -Force -ErrorAction SilentlyContinue
    } else { W "复制失败（无法读取归档内容）"; $ok['contentMatches'] = $false }

    W "=== 4) 写尝试（期望只读错误）==="
    $before = Get-FileState $ItemServerRelativeUrl
    if ($before) { W ("写入前 SOM 实况：{0} 字节 SHA256={1}" -f $before.Length, $before.Sha256) }
    $newFile = "${DriveLetter}:\a14-write-test.txt"
    try {
        Set-Content -LiteralPath $newFile -Value 'write test' -ErrorAction Stop
        # 新建"非归档"文件属于 SharePoint 正常行为（只读保护只针对归档文档），因此不作为失败项，仅记录
        W "创建新文件：成功（非归档路径，属正常行为，仅记录）"
        $ok['writeNewIsNormal'] = $true
        Remove-Item -LiteralPath $newFile -Force -ErrorAction SilentlyContinue
    } catch {
        W ("创建新文件：被拒绝 — {0}" -f $_.Exception.Message)
        $ok['writeNewIsNormal'] = $true
    }
    try {
        Set-Content -LiteralPath "${DriveLetter}:\$FileName" -Value 'tamper' -ErrorAction Stop
        W "覆盖归档文件：客户端报成功（注：WebDAV 重定向器有写回缓存，需用 SOM 实况判定）"
    } catch {
        W ("覆盖归档文件：被拒绝 ✔ — {0}" -f $_.Exception.Message)
    }
    $after = Get-FileState $ItemServerRelativeUrl
    if ($after) { W ("写入后 SOM 实况：{0} 字节 SHA256={1}" -f $after.Length, $after.Sha256) }
    $unchanged = ($before -and $after -and $before.Sha256 -eq $after.Sha256)
    W ("归档文件是否被改动：{0}" -f $(if ($unchanged) { '未改动 ✔（只读保护生效）' } else { '已被改动 ✘' }))
    $ok['overwriteRejected'] = [bool]$unchanged
    try {
        Remove-Item -LiteralPath "${DriveLetter}:\$FileName" -Force -ErrorAction Stop
        W "删除归档文件：成功 ✘（只读保护未生效）"
        $ok['deleteRejected'] = $false
    } catch {
        W ("删除归档文件：被拒绝 ✔ — {0}" -f $_.Exception.Message)
        $ok['deleteRejected'] = $true
    }
}

W "=== 5) 断开映射 ==="
& net use "${DriveLetter}:" /delete /y 2>&1 | ForEach-Object { W ("  " + $_) }

$failed = @($ok.Keys | Where-Object { -not $ok[$_] })
W ("汇总：{0}" -f (($ok.Keys | ForEach-Object { "$_=$($ok[$_])" }) -join ' '))
W ("结果：" + $(if ($failed.Count -eq 0) { 'A14 全部符合预期' } else { '失败项 ' + ($failed -join ', ') }))
W "drill-webdav-done"
