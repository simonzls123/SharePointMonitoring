<#
.SYNOPSIS
本机联调：启动 Mock 业务文件接口 + DocPreview 服务。

.EXAMPLE
  ./start-local.ps1 -FilesDir D:\...\files -Port 5188 -BusinessPort 5199
#>
[CmdletBinding()]
param(
    [string]$FilesDir = 'D:\code\SharePointMonitoring\output\docpreview-test\files',
    [int]$Port = 5188,
    [int]$BusinessPort = 5199,
    [string]$SofficePath = 'D:\code\SharePointMonitoring\output\lo-runtime\program\soffice.com',
    [switch]$SkipBuild,
    [switch]$Clean
)

$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..\..')).Path
$runDir = Join-Path $repo 'output\docpreview-test'
New-Item -ItemType Directory -Path $runDir -Force | Out-Null

$dotnetRoot = Join-Path $env:USERPROFILE '.dotnet'
$dotnet = Join-Path $dotnetRoot 'dotnet.exe'
if (-not (Test-Path $dotnet)) { $dotnet = 'dotnet' }

if (-not $SkipBuild) {
    # 必须用 publish 产物运行：dotnet build 的输出目录不带 wwwroot，页面会退化成兜底页
    Write-Host '发布 DocPreview（含 wwwroot 前端资源）…'
    & (Join-Path $PSScriptRoot 'build.ps1') -OutDir (Join-Path $repo 'output\docpreview-publish') -SkipWeb:$false | Out-Host
    if ($LASTEXITCODE -ne 0) { throw '发布失败' }
}

$appDir = Join-Path $repo 'output\docpreview-publish'
if ($Clean) {
    # 只清理本服务自己产出的运行时目录（缓存/临时/审计），用于拿到"冷启动"真实数据
    foreach ($name in 'cache', 'temp', 'logs') {
        $target = Join-Path $appDir $name
        if (Test-Path -LiteralPath $target) {
            Remove-Item -LiteralPath $target -Recurse -Force
            Write-Host "已清理 $target"
        }
    }
}

$mock = Start-Process -FilePath 'node' `
    -ArgumentList @((Join-Path $repo 'src\DocPreview\tools\mock-business.mjs'), $FilesDir, "$BusinessPort") `
    -WorkingDirectory $repo -PassThru -WindowStyle Hidden `
    -RedirectStandardOutput (Join-Path $runDir 'mock.out.log') `
    -RedirectStandardError (Join-Path $runDir 'mock.err.log')

$appDll = Join-Path $appDir 'DocPreview.dll'
$svc = Start-Process -FilePath $dotnet `
    -ArgumentList @($appDll, '--urls', "http://127.0.0.1:$Port",
                    '--Preview:AllowedHosts:0', '127.0.0.1',
                    '--Preview:AllowedHosts:1', 'localhost',
                    '--Conversion:SofficePath', $SofficePath) `
    -WorkingDirectory (Split-Path $appDll) -PassThru -WindowStyle Hidden `
    -RedirectStandardOutput (Join-Path $runDir 'svc.out.log') `
    -RedirectStandardError (Join-Path $runDir 'svc.err.log')

@{ mock = $mock.Id; service = $svc.Id; port = $Port; businessPort = $BusinessPort } |
    ConvertTo-Json | Set-Content (Join-Path $runDir 'pids.json')

$deadline = (Get-Date).AddSeconds(60)
while ((Get-Date) -lt $deadline) {
    Start-Sleep -Seconds 2
    try {
        $health = Invoke-RestMethod "http://127.0.0.1:$Port/health" -TimeoutSec 5
        Write-Host 'DocPreview 就绪：'
        $health | ConvertTo-Json -Depth 5
        exit 0
    } catch { }
}

Write-Warning 'DocPreview 未在 60 秒内就绪，日志：'
Get-Content (Join-Path $runDir 'svc.out.log') -Tail 30 -ErrorAction SilentlyContinue
Get-Content (Join-Path $runDir 'svc.err.log') -Tail 30 -ErrorAction SilentlyContinue
exit 1
