<# 停止本机联调进程（按 pids.json 精确杀，不动别的进程）。 #>
[CmdletBinding()]
param([string]$RunDir = 'D:\code\SharePointMonitoring\output\docpreview-test')

$file = Join-Path $RunDir 'pids.json'
if (-not (Test-Path $file)) { Write-Host '没有 pids.json，无需停止'; return }
$pids = Get-Content $file -Raw | ConvertFrom-Json
foreach ($id in @($pids.mock, $pids.service)) {
    try {
        $p = Get-Process -Id $id -ErrorAction Stop
        Stop-Process -Id $id -Force
        Write-Host "已停止 $($p.ProcessName) (PID $id)"
    } catch { Write-Host "PID $id 已不存在" }
}
Remove-Item $file -Force
