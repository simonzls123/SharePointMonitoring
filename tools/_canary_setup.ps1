# PRD V1.1 M5 远程金丝雀（远程执行内容）：从本机 HTTP 下载 agents.zip 并启动 3 个 Archive.Agent。
# 由 schtasks 在测试服务器上运行；Agent 心跳成功即验证闭环（无需回读）。
$ErrorActionPreference = "Stop"
$base = "http://192.0.2.27:8000"
$root = "C:\deployee\archive-canary"
New-Item -ItemType Directory -Force -Path $root | Out-Null
Invoke-WebRequest -Uri "$base/agents.zip" -OutFile "$root\agents.zip" -TimeoutSec 120
Expand-Archive -Path "$root\agents.zip" -DestinationPath $root -Force
foreach ($s in @("a", "b", "c")) {
    $exe = "$root\agent-$s\Archive.Agent.exe"
    if (Test-Path $exe) {
        Start-Process -FilePath $exe -ArgumentList "console" -WorkingDirectory "$root\agent-$s" -WindowStyle Hidden
        "started agent-$s" | Out-File "$root\setup-result.txt" -Append
    } else {
        "MISSING $exe" | Out-File "$root\setup-result.txt" -Append
    }
}
# 诊断回传：setup 结果 + Agent 进程数 + zip 大小（HTTP POST 回本机，绕过不可用的 SMB 读）
$r = if (Test-Path "$root\setup-result.txt") { (Get-Content -Raw "$root\setup-result.txt") } else { "" }
$p = (Get-Process -Name Archive.Agent | Measure-Object).Count
$d = if (Test-Path "$root\agents.zip") { (Get-Item "$root\agents.zip").Length } else { 0 }
try { Invoke-WebRequest -Method POST -Body ("setup=" + $r + "|procs=" + $p + "|ziplen=" + $d) -Uri "$base/diag.txt" -TimeoutSec 20 } catch { }

