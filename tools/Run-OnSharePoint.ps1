<#
.SYNOPSIS
Copy a script to the SharePoint server and run it there, then read back the log.

.DESCRIPTION
Transport = WMI (DCOM) 投送 + 服务器本地计划任务：
  - 远程 WMI 进程没有网络凭据（双跳失败）→ 连不上 SharePoint 配置库，所以不能在 WMI 进程里直接跑 SOM；
  - 改为用 WMI 在服务器上执行 `schtasks /create ... /ru <农场账号> /rp <口令>`（账户名在服务器本地可解析，
    且任务以本地登录会话运行、具备网络凭据），任务体是**不含口令**的 .cmd 包装脚本；
  - 不能以 SYSTEM 运行：SYSTEM 无农场访问权限（已验证）。
Flow: 复制脚本 + 生成 .cmd 包装 → WMI 创建并启动任务 → 轮询日志 → 打印日志 → 删除任务与包装。

.NOTES
Password comes from env var ARCHIVE_REMOTE_PASSWORD (never stored in the repo).
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$ScriptPath,
    [string]$ScriptArguments = '',
    [string]$RemoteHost = $(if ($env:ARCHIVE_REMOTE_HOST) { $env:ARCHIVE_REMOTE_HOST } else { '192.0.2.3' }),
    [string]$RemoteUser = $(if ($env:ARCHIVE_REMOTE_USER) { $env:ARCHIVE_REMOTE_USER } else { 'CONTOSO\svc-monitoring' }),
    [string]$RemoteShare = 'c$',
    [string]$RemoteDir = 'C:\SharePointMonitoring\tools',
    [string]$LogFile = '',
    [string]$LogDoneMarker = 'done',
    # 现场事故（2026-09-22）：多轮远程执行共用固定任务名 ArchiveRemoteRun，
    # 上一轮超时/收尾时的 schtasks /delete 会把**正在跑的下一轮**一起杀掉
    # （症状：远端日志停在半路、.started 只有开始行没有 exit 行）。
    # 默认改成带随机后缀的独立任务名，互不干扰。
    [string]$TaskName = '',
    [int]$TimeoutSeconds = 1800
)

$ErrorActionPreference = 'Stop'
if ([string]::IsNullOrWhiteSpace($TaskName)) {
    $TaskName = 'ArchiveRemoteRun-' + ([guid]::NewGuid().ToString('N').Substring(0, 6))
}
$password = $env:ARCHIVE_REMOTE_PASSWORD
if ([string]::IsNullOrWhiteSpace($password)) { throw '缺少环境变量 ARCHIVE_REMOTE_PASSWORD' }
if (-not (Test-Path -LiteralPath $ScriptPath)) { throw "脚本不存在: $ScriptPath" }

# ── IP 漂移自愈（2026-09-23 现场）─────────────────────────────────────────────
# 这两台是**虚拟机**：重开机 / 换网卡 / 切 VMnet 之后地址会变（实测 WIN-BTK47LMFDFJ
# 在 192.0.2.1 ↔ 192.0.2.4 ↔ 192.0.2.9 之间来回，WIN-0HCOS5TO4J1 也从 .3.19 挪过）。
# 现场教训：**不能只探 445 就认为地址是对的**——2026-09-23 实测 192.0.2.1 的 445 也通，
# 但它已经不是这台 VM 了（SMB 上读不到该机的身份标记 runtime-vm-id.txt），照跑就会把任务投到别人机器上。
# 因此判定顺序改成"以身份标记为准"：
#   ① 先把 -RemoteHost 归一成机器名（本身就是名字 / hosts.json 的当前地址 / 漂移历史里的旧地址）；
#   ② 机器名已知、但地址与 hosts.json 记录不一致 → 不信任传入的 IP，重新发现；
#   ③ 重新发现 = Find-Vms.ps1（DNS → 邻居表 → **身份标记文件**确认身份），取 445 可达的当前地址；
#   ④ 漂移结果记进 runtime\vm-host-history.json（与 Find-Vms.ps1 / Heal-Vms.ps1 同一格式）。
$repoRootDir = Split-Path -Parent $PSScriptRoot
$vmStatePath = Join-Path $repoRootDir 'runtime\hosts.json'
$vmHistoryPath = Join-Path $repoRootDir 'runtime\vm-host-history.json'
$vmRequestedHost = $RemoteHost

function Test-RemoteTcpPort {
    param([string]$TargetHost, [int]$Port = 445, [int]$TimeoutMs = 1500)
    $client = New-Object System.Net.Sockets.TcpClient
    try {
        $async = $client.BeginConnect($TargetHost, $Port, $null, $null)
        if (-not $async.AsyncWaitHandle.WaitOne($TimeoutMs)) { return $false }
        $client.EndConnect($async)
        return $client.Connected
    } catch { return $false } finally { $client.Close() }
}

function Get-VmMachineNameForHost {
    param([string]$CandidateHost)
    if (Test-Path -LiteralPath $vmStatePath) {
        try {
            $s = Get-Content -LiteralPath $vmStatePath -Raw | ConvertFrom-Json
            foreach ($prop in $s.PSObject.Properties) {
                if ($prop.Name -eq $CandidateHost) { return $prop.Name }
                if (@($prop.Value.Addresses) -contains $CandidateHost) { return $prop.Name }
            }
        } catch { }
    }
    # hosts.json 只记**当前**地址：老 IP（192.0.2.1 / 192.0.2.9）要翻漂移历史才认得出属于哪台。
    if (Test-Path -LiteralPath $vmHistoryPath) {
        try {
            $h = Get-Content -LiteralPath $vmHistoryPath -Raw | ConvertFrom-Json
            foreach ($prop in $h.PSObject.Properties) {
                if (@($prop.Value | Where-Object { $_ -and $_.ip -eq $CandidateHost }).Count -gt 0) { return $prop.Name }
            }
        } catch { }
    }
    if ($CandidateHost -notmatch '^\d+\.\d+\.\d+\.\d+$') { return $CandidateHost }
    return $null
}

function Get-VmRecordedAddresses {
    param([string]$ForMachine)
    if (Test-Path -LiteralPath $vmStatePath) {
        try {
            $s = Get-Content -LiteralPath $vmStatePath -Raw | ConvertFrom-Json
            $entry = $s.PSObject.Properties | Where-Object { $_.Name -eq $ForMachine } | Select-Object -First 1
            if ($entry) { return @($entry.Value.Addresses) }
        } catch { }
    }
    return @()
}

function Read-RemoteVmMarker {
    param([string]$TargetHost)
    $share = "\\$TargetHost\c$"
    try {
        if (-not (Test-Path -LiteralPath (Join-Path $share 'Windows'))) {
            & net use $share /delete 2>&1 | Out-Null
            & net use $share /user:$RemoteUser $password 2>&1 | Out-Null
        }
        $marker = Join-Path $share 'SharePointMonitoring\runtime-vm-id.txt'
        if (Test-Path -LiteralPath $marker) { return (Get-Content -LiteralPath $marker -Raw -ErrorAction Stop).Trim() }
    } catch { }
    return $null
}

$vmMachineName = Get-VmMachineNameForHost -CandidateHost $RemoteHost

# 裸 IP 且任何记录里都没见过 → 不允许"看着 445 通就往上跑"（现场 192.0.2.1 就是这种：
# 445 通、但已不是这台 VM）。必须先读到身份标记，承认它就是我们管理的某台 VM 才继续。
if (-not $vmMachineName) {
    if (-not (Test-RemoteTcpPort -TargetHost $RemoteHost)) {
        throw "$RemoteHost 的 445 不通，且 hosts.json / vm-host-history.json 里都没有它 → 请用 -RemoteHost <机器名>（如 WIN-0HCOS5TO4J1），或用 tools\Find-Vms.ps1 重新发现"
    }
    $markerName = Read-RemoteVmMarker -TargetHost $RemoteHost
    if (-not $markerName) {
        throw "$RemoteHost 的 445 通，但读不到身份标记（\\$RemoteHost\c$\SharePointMonitoring\runtime-vm-id.txt）→ 它不属于我们管理的 VM，拒绝在其上执行。请用 -RemoteHost <机器名>"
    }
    Write-Host ("身份标记确认：$RemoteHost = $markerName")
    $vmMachineName = $markerName
}

# 传的是**机器名**时，先看记录里的当前地址能不能直连：能就免掉一次整网段扫描（现场每次约 10s）。
# 记录里的地址都不通，才走下面的 Find-Vms 重新发现。
if ($vmMachineName -and $RemoteHost -eq $vmMachineName) {
    foreach ($addr in @(Get-VmRecordedAddresses -ForMachine $vmMachineName)) {
        if (Test-RemoteTcpPort -TargetHost $addr) {
            Write-Host ("按记录直连：$vmMachineName = $addr（跳过网段扫描）")
            $RemoteHost = $addr
            $env:ARCHIVE_REMOTE_HOST = $addr
            break
        }
    }
}

$vmNeedResolve = $false
$vmReason = ''
if (-not (Test-RemoteTcpPort -TargetHost $RemoteHost)) {
    $vmNeedResolve = $true
    $vmReason = "$RemoteHost 的 445 不通"
} elseif ($vmMachineName) {
    $vmRecorded = @(Get-VmRecordedAddresses -ForMachine $vmMachineName)
    if (@($vmRecorded) -notcontains $RemoteHost) {
        $vmNeedResolve = $true
        $vmReason = ("$RemoteHost 与记录里 $vmMachineName 的当前地址（" + ($vmRecorded -join ', ') + "）不一致")
    }
}

if ($vmNeedResolve -and $vmMachineName) {
    Write-Host ("!! 地址需要重新确认：$vmReason → 按身份标记重新发现 $vmMachineName")
    & (Join-Path $PSScriptRoot 'Find-Vms.ps1') -MachineNames $vmMachineName 2>&1 | ForEach-Object { Write-Host ('  ' + $_) }
    $vmNewAddr = $null
    foreach ($addr in @(Get-VmRecordedAddresses -ForMachine $vmMachineName)) {
        if (Test-RemoteTcpPort -TargetHost $addr) { $vmNewAddr = $addr; break }
    }
    if ($vmNewAddr) {
        if ($vmNewAddr -ne $RemoteHost) {
            Write-Host ("== IP 漂移自愈：$vmMachineName   $vmRequestedHost -> $vmNewAddr")
            try {
                $hist = @{}
                if (Test-Path -LiteralPath $vmHistoryPath) {
                    try {
                        (Get-Content -LiteralPath $vmHistoryPath -Raw | ConvertFrom-Json).PSObject.Properties |
                            ForEach-Object { $hist[$_.Name] = @($_.Value) }
                    } catch { $hist = @{} }
                }
                $rows = @()
                if ($hist.ContainsKey($vmMachineName)) { $rows = @($hist[$vmMachineName] | Where-Object { $_ -and $_.ip }) }
                if (-not (@($rows) | Where-Object { $_.ip -eq $vmNewAddr })) {
                    $rows += [pscustomobject]@{ ip = $vmNewAddr; at = (Get-Date).ToString('o') }
                }
                $hist[$vmMachineName] = $rows
                $hist | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $vmHistoryPath -Encoding UTF8
            } catch { Write-Host ('  漂移历史写入失败（不影响本次执行）：' + $_.Exception.Message) }
            $RemoteHost = $vmNewAddr
            $env:ARCHIVE_REMOTE_HOST = $vmNewAddr
        }
    } elseif (Test-RemoteTcpPort -TargetHost $RemoteHost) {
        Write-Host ("!! 重新发现没拿到可用地址，退回用传入的 $RemoteHost（身份未经标记确认，结果请自行核对）")
    } else {
        throw "自动重新发现失败：$vmMachineName 没有任何地址的 445 可达（传入地址 $vmRequestedHost 也不通）"
    }
} elseif ($vmNeedResolve) {
    throw "无法判断 $RemoteHost 属于哪台机器（hosts.json / vm-host-history.json 里都没有它），且 445 不通 → 请改用 -RemoteHost <机器名>，如 WIN-0HCOS5TO4J1"
}

$relativeDir = $RemoteDir -replace '^[A-Za-z]:\\', ''
$uncDir = "\\$RemoteHost\$RemoteShare\$relativeDir"

# 这些测试机是 VM（IP 会变、SMB 会话会掉），现场踩过"路径不存在 / Access denied"。
# 先用已知凭据建立 \\<host>\c$ 会话，再投送脚本；已经有会话就直接跳过。
$shareRoot = "\\$RemoteHost\$RemoteShare"
try {
    if (-not (Test-Path -LiteralPath (Join-Path $shareRoot 'Windows'))) {
        & net use $shareRoot /delete 2>&1 | Out-Null
        $useOut = & net use $shareRoot /user:$RemoteUser $password 2>&1
        Write-Host ("已重建 SMB 会话 {0}：{1}" -f $shareRoot, ($useOut | Select-Object -First 1))
    }
} catch { Write-Host ("建立 SMB 会话失败（继续尝试）：" + $_.Exception.Message) }

if (-not (Test-Path -LiteralPath $uncDir)) { New-Item -ItemType Directory -Path $uncDir -Force | Out-Null }
$leaf = Split-Path -Leaf $ScriptPath
$remotePath = Join-Path $RemoteDir $leaf
# 必须以 UTF-8 **带 BOM** 投送：目标机是 Windows PowerShell 5.1，无 BOM 的 UTF-8 会按 ANSI 解析，
# 含中文注释的脚本直接解析失败（实测：进程 0.25s 退出码 1，且完全不产生日志）。
$scriptText = Get-Content -LiteralPath $ScriptPath -Raw -Encoding UTF8
[System.IO.File]::WriteAllText((Join-Path $uncDir $leaf), $scriptText, (New-Object System.Text.UTF8Encoding($true)))
Write-Host "已投送（UTF-8 with BOM）: $remotePath"

# 无口令的 .cmd 包装（供计划任务调用）
$wrapperLeaf = 'run-' + [System.IO.Path]::GetFileNameWithoutExtension($leaf) + '.cmd'
$wrapperContent = @(
    '@echo off',
    ('echo started %DATE% %TIME% > "{0}"' -f ($remotePath -replace '\.ps1$', '.started')),
    ('powershell.exe -NoProfile -ExecutionPolicy Bypass -File "{0}" {1}' -f $remotePath, $ScriptArguments).Trim(),
    ('echo exit=%ERRORLEVEL% %DATE% %TIME% >> "{0}"' -f ($remotePath -replace '\.ps1$', '.started')),
    'exit /b %ERRORLEVEL%'
) -join "`r`n"
Set-Content -LiteralPath (Join-Path $uncDir $wrapperLeaf) -Value $wrapperContent -Encoding ASCII
$wrapperPath = Join-Path $RemoteDir $wrapperLeaf
$cmdLogLeaf = 'run-' + [System.IO.Path]::GetFileNameWithoutExtension($leaf) + '.task.log'
$cmdLogPath = Join-Path $RemoteDir $cmdLogLeaf

$sec = ConvertTo-SecureString $password -AsPlainText -Force
$cred = New-Object System.Management.Automation.PSCredential($RemoteUser, $sec)
# 日志基线必须在**启动任务之前**取：远端脚本开头会 Set-Content 重写日志，
# 启动后再取就可能把新内容当成基线（行数相同时 Select-Object -Skip 直接筛空 → 白等满超时，本轮实测）。
$startedUnc = "\\$RemoteHost\$RemoteShare\$(($remotePath -replace '\.ps1$', '.started') -replace '^[A-Za-z]:\\', '')"
$logUnc = if ($LogFile) { "\\$RemoteHost\$RemoteShare\$($LogFile -replace '^[A-Za-z]:\\', '')" } else { $null }
$before = if ($logUnc -and (Test-Path -LiteralPath $logUnc)) { @(Get-Content -LiteralPath $logUnc -Encoding UTF8).Count } else { 0 }
# 除了行数，还记一下写入时间：远端脚本惯例是开头 Set-Content **整份重写**日志，
# 行数与上一轮相同的话，按行号切片会得到空集（本轮实测：日志"没回显"）。
$logWriteBefore = if ($logUnc -and (Test-Path -LiteralPath $logUnc)) { (Get-Item -LiteralPath $logUnc).LastWriteTimeUtc } else { [datetime]::MinValue }

$session = $null
$taskName = $TaskName
try {
    $opt = New-CimSessionOption -Protocol Dcom
    $session = New-CimSession -ComputerName $RemoteHost -Credential $cred -SessionOption $opt -ErrorAction Stop
    # 把 schtasks 的创建/启动/查询输出重定向到服务器文件，便于诊断（任务名/执行账户已解析在服务器侧）
    $commandLine = 'cmd.exe /c (schtasks /create /tn {0} /tr {1} /sc once /st 23:59 /ru {2} /rp {3} /f && schtasks /run /tn {0} && schtasks /query /tn {0} /fo LIST /v) > {4} 2>&1' -f `
        $taskName, $wrapperPath, $RemoteUser, $password, $cmdLogPath
    Write-Host "远端创建并启动计划任务: $taskName（以 $RemoteUser 运行）"
    $r = Invoke-CimMethod -CimSession $session -ClassName Win32_Process -MethodName Create -Arguments @{ CommandLine = $commandLine }
    if ($r.ReturnValue -ne 0) { throw "Win32_Process.Create 失败，ReturnValue=$($r.ReturnValue)" }
    Write-Host "ProcessId=$($r.ProcessId)"

    if ($LogFile) {
        $taskLogUnc = "\\$RemoteHost\$RemoteShare\$($cmdLogPath -replace '^[A-Za-z]:\\', '')"
        for ($w = 0; $w -lt 6; $w++) { if (Test-Path -LiteralPath $taskLogUnc) { break }; Start-Sleep -Seconds 5 }
        if (Test-Path -LiteralPath $taskLogUnc) {
            Write-Host "==== schtasks 输出 ===="
            Get-Content -LiteralPath $taskLogUnc -Encoding UTF8 -ErrorAction SilentlyContinue |
                Select-String -Pattern 'SUCCESS|ERROR|Last Result|上次运行结果|Status|状态|Task To Run|要运行的任务' |
                ForEach-Object { Write-Host ('  ' + $_.Line.Trim()) }
        }
        $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
        $runFinished = $false
        while ((Get-Date) -lt $deadline) {
            Start-Sleep -Seconds 5
            # 首选的完成信号：包装 .cmd 的 exit 面包屑（比"日志里出现 done 字样"更可靠——
            # 远端脚本重写日志后行数可能与基线相同，此时按行号切片会筛空，白等满 TimeoutSeconds）。
            if (Test-Path -LiteralPath $startedUnc) {
                $crumbs = @(Get-Content -LiteralPath $startedUnc -Encoding Default -ErrorAction SilentlyContinue)
                if ($crumbs -and (($crumbs -join "`n") -match 'exit=')) { $runFinished = $true; break }
            }
            if (Test-Path -LiteralPath $logUnc) {
                $lines = @(Get-Content -LiteralPath $logUnc -Encoding UTF8)
                if ($lines.Count -lt $before) { $before = 0 }   # 日志被重写（行数变少）→ 基准归零
                $new = @($lines | Select-Object -Skip $before)
                if ($new.Count -gt 0 -and ($new -join "`n") -match [regex]::Escape($LogDoneMarker)) { $runFinished = $true; break }
            }
        }
        if (Test-Path -LiteralPath $startedUnc) {
            Write-Host "==== 包装脚本面包屑 ===="
            Get-Content -LiteralPath $startedUnc -Encoding Default | ForEach-Object { Write-Host ('  ' + $_) }
        } else { Write-Host "包装脚本未留下面包屑（.cmd 未被执行）" }
        if (-not $runFinished) { Write-Host ("!! 未在 {0}s 内看到完成信号（exit 面包屑 / 日志标记），以下为当前日志快照" -f $TimeoutSeconds) }

        Write-Host "==== 远端日志（$LogFile）===="
        if (Test-Path -LiteralPath $logUnc) {
            $finalLines = @(Get-Content -LiteralPath $logUnc -Encoding UTF8)
            $logWriteAfter = (Get-Item -LiteralPath $logUnc).LastWriteTimeUtc
            # 被整份重写过（写入时间变了）就整份打出来，不按行号切片
            if ($finalLines.Count -lt $before -or $logWriteAfter -gt $logWriteBefore) { $before = 0 }
            $finalLines | Select-Object -Skip $before | ForEach-Object { Write-Host $_ }
        } else { Write-Host '（无日志内容）' }
    }
}
finally {
    try {
        if ($session) {
            $del = 'cmd.exe /c schtasks /delete /tn {0} /f' -f $taskName
            [void](Invoke-CimMethod -CimSession $session -ClassName Win32_Process -MethodName Create -Arguments @{ CommandLine = $del })
        }
    } catch { }
    if ($session) { Remove-CimSession $session }
    try { Remove-Item -LiteralPath (Join-Path $uncDir $wrapperLeaf) -Force -ErrorAction SilentlyContinue } catch { }
}
