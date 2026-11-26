<#
.SYNOPSIS
    在 SharePoint Farm 服务器上一次性跑通预检 + 采集 + Archive.Agent 测试。

.DESCRIPTION
    1. 跑 SharePoint 预检（Snap-in / PowerShell 版本 / Farm 状态）
    2. 跑只读采集（Web Application / Content DB / Site Collection / Health / Timer Jobs）
    3. 启动 Archive.Agent 控制台模式，连接中心 Api 拉取归档任务
    4. 全部输出写到 share\results 目录，便于回收

    必须用 Windows PowerShell 5.1（不要用 PowerShell 7）。
    必须在已加入 SharePoint Farm 的服务器上运行。

.PARAMETER ShareRoot
    共享根目录。默认 C:\Users\User\Documents\sharefolder。

.PARAMETER CenterApiUrl
    中心 API 地址，Archive.Agent 用来 claim 任务。默认指向我的开发机。
#>
[CmdletBinding()]
param(
    [string]$ShareRoot = "C:\Users\User\Documents\sharefolder",
    [string]$CenterApiUrl = "http://192.0.2.9:5577",
    [int]$AgentRunSeconds = 30
)

$ErrorActionPreference = "Continue"
$results = Join-Path $ShareRoot "results"
New-Item $results -ItemType Directory -Force | Out-Null

function Log([string]$msg) {
    $line = "[$([DateTime]::UtcNow.ToString('o'))] $msg"
    Write-Host $line
    Add-Content -Path (Join-Path $results "bootstrap.log") -Value $line
}

Log "PowerShell 版本: $($PSVersionTable.PSVersion); Edition: $($PSVersionTable.PSEdition); 64-bit: $([Environment]::Is64BitProcess)"
Log "计算机: $env:COMPUTERNAME 用户: $env:USERDOMAIN\$env:USERNAME"

# ===== 1. 预检 =====
Log "===== 1. 预检 ====="
try {
    $prereq = & (Join-Path $ShareRoot "scripts\Test-SharePointPrerequisites.ps1") 2>&1 | Out-String
    $prereq | Out-File (Join-Path $results "01-prereq.json") -Encoding UTF8
    Log "预检结果已写入 results\01-prereq.json"
} catch {
    Log "预检失败: $($_.Exception.Message)"
}

# ===== 2. 采集 =====
Log "===== 2. 只读采集 ====="
try {
    $inv = & (Join-Path $ShareRoot "scripts\Collect-SharePointInventory.ps1") 2>&1 | Out-String
    $inv | Out-File (Join-Path $results "02-inventory.json") -Encoding UTF8
    Log "采集结果已写入 results\02-inventory.json"
} catch {
    Log "采集失败: $($_.Exception.Message)"
}

# ===== 3. Archive.Agent 控制台模式联通中心 =====
Log "===== 3. Archive.Agent ====="
$agentDir = Join-Path $ShareRoot "Archive.Agent"
$configPath = Join-Path $agentDir "archiveagent.config.json"

# 写入配置：中心 API 地址、存储路径
$config = [ordered]@{
    AgentId = "ARCHIVE-AGENT-SP207"
    CenterBaseUrl = $CenterApiUrl
    Token = "demo-agent-token"
    Version = "1.0.0"
    PollIntervalSeconds = 5
    LeaseSeconds = 300
    StorageRoot = "C:\ProgramData\ArchiveAgent\store"
    SharePointRoot = "C:\ProgramData\ArchiveAgent\sp-sim"
    MaxBytesPerSecond = 0
    MaxRetries = 3
}
$config | ConvertTo-Json | Out-File $configPath -Encoding UTF8
Log "Archive.Agent 配置已写入 $configPath"

# 启动 console 模式，限定时间后停止
$agentLog = Join-Path $results "03-agent-output.log"
$agentExe = Join-Path $agentDir "Archive.Agent.exe"
if (-not (Test-Path $agentExe)) {
    Log "找不到 $agentExe"
} else {
    Log "启动 Archive.Agent console，将运行 $AgentRunSeconds 秒"
    $proc = Start-Process -FilePath $agentExe -ArgumentList "console" -WorkingDirectory $agentDir `
        -RedirectStandardOutput $agentLog -RedirectStandardError (Join-Path $results "03-agent-err.log") `
        -PassThru -NoNewWindow

    Start-Sleep -Seconds $AgentRunSeconds
    if (-not $proc.HasExited) {
        Log "停止 Archive.Agent 进程 PID=$($proc.Id)"
        try { Stop-Process -Id $proc.Id -Force } catch { }
    }
    Log "Archive.Agent 退出码: $($proc.ExitCode)"
}

Log "===== 完成 ====="
Log "结果目录: $results"
Get-ChildItem $results | Select-Object Name, Length, LastWriteTime | Format-Table -AutoSize
