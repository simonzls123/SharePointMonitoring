<#
.SYNOPSIS
在后台起"本机预览演示"服务，并等它就绪后打印访问地址。

.DESCRIPTION
农场未部署/不可用时，用它在开发机上直接看预览效果：
  http://localhost:5177/preview-demo.html
进程以隐藏窗口常驻；结束用 `node` 进程或 Stop-Process（见脚本输出里的 PID）。
#>
[CmdletBinding()]
param([int]$Port = 5177)
$ErrorActionPreference = 'Continue'
$web = Split-Path -Parent $PSScriptRoot
$log = Join-Path $env:TEMP 'preview-demo.log'
$stdout = Join-Path $env:TEMP 'preview-demo.out.txt'
$err = Join-Path $env:TEMP 'preview-demo.err.txt'
$env:PORT = "$Port"
$p = Start-Process -FilePath 'node' -ArgumentList @('scripts/preview-demo.mjs') -WorkingDirectory $web `
    -PassThru -WindowStyle Hidden -RedirectStandardOutput $stdout -RedirectStandardError $err
Write-Host ("演示服务进程 PID={0}" -f $p.Id)
$ok = $false
for ($i = 0; $i -lt 20; $i++) {
    Start-Sleep -Seconds 2
    try {
        $r = Invoke-WebRequest ("http://127.0.0.1:{0}/preview-demo.html" -f $Port) -TimeoutSec 4 -UseBasicParsing
        if ($r.StatusCode -eq 200) { $ok = $true; break }
    } catch { }
}
if ($ok) {
    Write-Host ("就绪：http://localhost:{0}/preview-demo.html" -f $Port)
} else {
    Write-Host '未就绪，错误输出：'
    Get-Content $err -Tail 20 -ErrorAction SilentlyContinue | ForEach-Object { Write-Host ('  ' + $_) }
    Get-Content $stdout -Tail 20 -ErrorAction SilentlyContinue | ForEach-Object { Write-Host ('  ' + $_) }
}
Write-Host 'start-demo-done'
