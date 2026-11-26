<#
.SYNOPSIS
在 WFE 服务器上重建并部署 Archive.OnlineOpen 模块（net472，需 SOM 符号）。

.DESCRIPTION
1) dotnet publish src\Archive.OnlineOpen -c Release -p:EnableSharePointSom=true -o <stage>
2) 校验 Archive.OnlineOpen.dll / Archive.Core.dll 已生成
3) 调 Deploy-OnlineOpen.ps1 -Action deploy（复制到 web 应用 bin、注册模块、补绑定重定向、回收应用池）
4) 回读 web.config 里的关键 appSettings（SitePaths 等），提醒本次写入值

注意：Deploy-OnlineOpen 会把 SitePaths 覆盖成本次传入的值 —— 多站点/多农场时务必传对本机农场的站点，
部署后建议再跑一次 tools\Sync-OnlineOpenSitePathsFromCenter.ps1 由中心策略推导，避免手抖写错。

.EXAMPLE
.\Run-OnSharePoint.ps1 -ScriptPath .\tools\BuildAndDeploy-OnlineOpen.ps1 `
  -ScriptArguments '-SitePaths /sites/CodexArchive -SomHost http://192.0.2.1' `
  -LogFile C:\SharePointMonitoring\tools\build-deploy-onlineopen.log -LogDoneMarker build-deploy-onlineopen-done
#>
[CmdletBinding()]
param(
    [string]$Project = 'C:\SharePointMonitoring\_src\src\Archive.OnlineOpen\Archive.OnlineOpen.csproj',
    [string]$StageDir = 'C:\SharePointMonitoring\OnlineOpenStage',
    [string]$WebAppPath = 'C:\inetpub\wwwroot\wss\VirtualDirectories\80',
    [string]$SitePaths = '/sites/ArchTest01',
    [string]$SomHost = 'http://win-0hcos5to4j1',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\build-deploy-onlineopen.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value ("[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m) -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# 重建部署 OnlineOpen " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8

if (-not (Test-Path -LiteralPath $Project)) { W ("!!! 找不到工程 " + $Project); exit 1 }
New-Item -ItemType Directory -Path $StageDir -Force | Out-Null
W ("publish -> " + $StageDir)
& dotnet publish $Project -c Release -o $StageDir -p:EnableSharePointSom=true --nologo -v m 2>&1 | ForEach-Object { W ("  " + $_) }
W ("退出码 " + $LASTEXITCODE)

foreach ($f in @('Archive.OnlineOpen.dll', 'Archive.Core.dll')) {
    $p = Join-Path $StageDir $f
    if (Test-Path -LiteralPath $p) { W ("  OK {0} {1} 字节" -f $f, (Get-Item -LiteralPath $p).Length) }
    else { W ("!!! 缺少 " + $f); exit 1 }
}

& 'C:\SharePointMonitoring\tools\Deploy-OnlineOpen.ps1' -Action deploy -StageDir $StageDir -WebAppPath $WebAppPath -SitePaths $SitePaths -SomHost $SomHost

W ""
W "== 部署后回读 =="
$wc = Join-Path $WebAppPath 'web.config'
if (Test-Path -LiteralPath $wc) {
    Select-String -Path $wc -Pattern 'ArchiveOnlineOpen:(SitePaths|CenterBaseUrl|DocPreviewBaseUrl|FailOpen|SomHost)' | ForEach-Object { W ("  " + $_.Line.Trim()) }
}
$binDll = Join-Path $WebAppPath 'bin\Archive.OnlineOpen.dll'
if (Test-Path -LiteralPath $binDll) {
    $v = (Get-Item -LiteralPath $binDll)
    W ("  bin\Archive.OnlineOpen.dll 写入于 {0}，{1} 字节" -f $v.LastWriteTime, $v.Length)
}
W "build-deploy-onlineopen-done"
