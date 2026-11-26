<#
.SYNOPSIS
归档 Agent 现场诊断：服务状态 / 安装目录 / 配置（脱敏）/ 日志尾部 / 从本机直连中心 API。

.DESCRIPTION
用途：中心库 `archive_agent_worker.last_error` 有值（例如「发送请求时出错。」）时，
先在这台机器上确认"是 Agent 挂了、还是它连不上中心、还是它连不上 SharePoint"。
只读，不改任何状态、不重启服务。

.EXAMPLE
.\tools\Run-OnSharePoint.ps1 -ScriptPath tools\Diag-AgentState.ps1 -RemoteHost WIN-BTK47LMFDFJ `
    -LogFile C:\SharePointMonitoring\tools\diag-agent-state.log -LogDoneMarker diag-agent-state-done
#>
[CmdletBinding()]
param(
    [string]$CenterUrl = 'http://192.0.2.3:5000',
    [int]$LogTail = 40,
    [string[]]$InstallDirs = @(
        'C:\SharePointMonitoring\ArchiveAgent',
        'C:\SharePointMonitoring\ArchiveAgentSom',
        'C:\SharePointMonitoring\Agent',
        'C:\SharePointMonitoring\AgentSom'
    ),
    [string]$LogPath = 'C:\SharePointMonitoring\tools\diag-agent-state.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# agent 状态诊断 " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8
W ("主机: " + $env:COMPUTERNAME + "  用户: " + $env:USERDOMAIN + '\' + $env:USERNAME)

W ''
W '== 1. 相关服务 =='
$svc = Get-Service | Where-Object { $_.Name -match 'Archive|Monitoring|SqlCollector' -or $_.DisplayName -match 'Archive|Monitoring' }
if ($svc) {
    $svc | Sort-Object Name | ForEach-Object {
        $wmi = try { Get-CimInstance Win32_Service -Filter ("Name='" + $_.Name + "'") -ErrorAction Stop } catch { $null }
        W ("  {0,-34} {1,-8} Start={2,-10} 运行账号={3}" -f $_.Name, $_.Status, $_.StartType, $(if ($wmi) { $wmi.StartName } else { '?' }))
        if ($wmi -and $wmi.ProcessId -gt 0) {
            $p = try { Get-Process -Id $wmi.ProcessId -ErrorAction Stop } catch { $null }
            if ($p) { W ("       PID={0} 启动于={1} 内存={2:n0}MB" -f $p.Id, $p.StartTime, ($p.WorkingSet64 / 1MB)) }
        }
    }
} else { W '  （没有匹配的 Archive/Monitoring 服务）' }

foreach ($dir in $InstallDirs) {
    W ''
    W ("== 2. 安装目录 " + $dir + " ==")
    if (-not (Test-Path -LiteralPath $dir)) { W '  （不存在）'; continue }
    $cfg = Join-Path $dir 'archiveagent.config.json'
    if (Test-Path -LiteralPath $cfg) {
        W ("  配置 " + $cfg + "（敏感值已脱敏）：")
        try {
            $j = Get-Content -LiteralPath $cfg -Raw | ConvertFrom-Json
            $j.PSObject.Properties | ForEach-Object {
                $v = [string]$_.Value
                if ($_.Name -match '(?i)token|secret|password|encryptionkey') { $v = '<脱敏>' }
                W ("    " + $_.Name + " = " + $v)
            }
        } catch { W ("    解析失败: " + $_.Exception.Message) }
    } else { W '  （没有 archiveagent.config.json）' }

    $exe = Get-ChildItem -LiteralPath $dir -Filter 'Archive.Agent.exe' -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($exe) { W ("  程序集: {0}  大小={1:n0}  修改于={2}" -f $exe.FullName, $exe.Length, $exe.LastWriteTime) }

    $agentLog = Join-Path $dir 'logs\archive-agent.log'
    if (Test-Path -LiteralPath $agentLog) {
        $f = Get-Item -LiteralPath $agentLog
        W ("  日志: {0}  大小={1:n0}  修改于={2}" -f $agentLog, $f.Length, $f.LastWriteTime)
        W ("  ---- 末尾 " + $LogTail + " 行 ----")
        Get-Content -LiteralPath $agentLog -Tail $LogTail -Encoding UTF8 | ForEach-Object { W ('    ' + $_) }
    } else { W ("  （没有日志 " + $agentLog + "）") }
}

W ''
W ("== 3. 从本机直连中心 API " + $CenterUrl + " ==")
foreach ($u in @("$CenterUrl/health", "$CenterUrl/api/archive/settings", "$CenterUrl/api/archive/items?status=Candidate")) {
    try {
        $sw = [Diagnostics.Stopwatch]::StartNew()
        $r = Invoke-WebRequest -Uri $u -TimeoutSec 15 -UseBasicParsing
        W ("  {0} -> {1} {2:n0}ms len={3}" -f $u, $r.StatusCode, $sw.Elapsed.TotalMilliseconds, $r.RawContentLength)
    } catch {
        $resp = $_.Exception.Response
        $code = if ($resp) { [int]$resp.StatusCode } else { 0 }
        W ("  {0} -> 异常 状态码={1} {2}" -f $u, $code, $_.Exception.Message)
    }
}

W ''
W '== 4. 本机与 SharePoint 自身连通 =='
foreach ($u in @('http://localhost/', 'http://' + $env:COMPUTERNAME + '/')) {
    try {
        $r = Invoke-WebRequest -Uri $u -TimeoutSec 10 -UseBasicParsing
        W ("  {0} -> {1}" -f $u, $r.StatusCode)
    } catch {
        $resp = $_.Exception.Response
        $code = if ($resp) { [int]$resp.StatusCode } else { 0 }
        W ("  {0} -> 状态码={1}（401 属正常：Windows 集成认证挑战）" -f $u, $code)
    }
}
W 'diag-agent-state-done'
