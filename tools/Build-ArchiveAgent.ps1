<#
.SYNOPSIS
在 SharePoint 服务器本地构建归档 Agent（**必须带 -p:EnableSharePointSom=true**）。

.DESCRIPTION
Archive.Agent 的网关实现被 `#if SHAREPOINT_SOM` 包着：
  定义符号 → SomSharePointGateway（真实服务器对象模型）
  未定义  → LocalFileSharePointGateway（本地模拟目录）
现场事故（2026-09-22）：在开发机（没有 SharePoint）上普通构建后部署，
Agent 变成"模拟网关"版本 —— 心跳/扫描/心跳都正常，但所有 SOM 操作（复核、归档、还原、写占位）
都落到本地模拟目录，R5 复核闸门因此把每个候选都判成"文件不存在（扫描后已被移动/删除）"。
所以**归档 Agent 只能在 Farm 服务器上带 SOM 符号构建**。

.EXAMPLE
.\Build-ArchiveAgent.ps1
#>
[CmdletBinding()]
param(
    [string]$Project = 'C:\SharePointMonitoring\_src\src\Archive.Agent\Archive.Agent.csproj',
    [string]$OutRoot = 'C:\SharePointMonitoring\_build',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\build-archive-agent.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    Write-Host $m
    try { Add-Content -LiteralPath $LogPath -Value ("[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m) -Encoding UTF8 } catch { }
}
Set-Content -LiteralPath $LogPath -Value ("# 构建归档 Agent(SOM) " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8

$isapi = 'C:\Program Files\Common Files\microsoft shared\Web Server Extensions\16\ISAPI\Microsoft.SharePoint.dll'
if (-not (Test-Path -LiteralPath $isapi)) { throw "找不到 SharePoint 程序集（必须在 Farm 服务器上构建）：$isapi" }
W ("SharePoint 程序集存在：{0}  ({1:yyyy-MM-dd})" -f $isapi, (Get-Item -LiteralPath $isapi).LastWriteTime)

$out = Join-Path $OutRoot ("archive-agent-som-" + (Get-Date -Format 'yyyyMMdd-HHmmss'))
New-Item -ItemType Directory -Path $out -Force | Out-Null
W ("输出目录 {0}" -f $out)
W "开始 publish（net472 + EnableSharePointSom=true）"
& dotnet publish $Project -c Release -o $out -p:EnableSharePointSom=true --nologo -v m 2>&1 | ForEach-Object { W ("  " + $_) }
W ("dotnet publish 退出码 {0}" -f $LASTEXITCODE)

$exe = Join-Path $out 'Archive.Agent.exe'
if (Test-Path -LiteralPath $exe) {
    W ("OK: {0}  {1} 字节" -f $exe, (Get-Item -LiteralPath $exe).Length)
    # 自检：SOM 版本应引用 Microsoft.SharePoint（含 SomSharePointGateway 类型名）
    $bytes = [System.IO.File]::ReadAllBytes($exe)
    $text = [System.Text.Encoding]::Unicode.GetString($bytes) + [System.Text.Encoding]::UTF8.GetString($bytes)
    W ("自检 SomSharePointGateway 类型名: {0}" -f $(if ($text -match 'SomSharePointGateway') { '在（SOM 版）' } else { '不在（疑似模拟版！）' }))
    W ("自检 Microsoft.SharePoint 引用: {0}" -f $(if ($text -match 'Microsoft\.SharePoint') { '在' } else { '不在' }))
} else { W "失败：未生成 Archive.Agent.exe" }
W "done"
