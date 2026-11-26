<#
.SYNOPSIS
目标机安装 .NET Hosting Bundle（提供 AspNetCoreModuleV2，IIS 直接托管 ASP.NET Core 的唯一前置）。

.NOTES
  PRD §13.5：LibreOffice 不装；Hosting Bundle 是 IIS 启动 ASP.NET Core 需要的一次性组件。
  安装会重启 IIS（WAS/W3SVC），会短暂中断 SharePoint —— 装完必须做 SharePoint 回归。
#>
[CmdletBinding()]
param(
    [string]$Installer = 'C:\WebApps\DocPreview\.installers\dotnet-hosting-10.0.10-win.exe',
    [string]$LogFile = 'C:\SharePointMonitoring\tools\docpreview-hostingbundle.log'
)

$lines = New-Object System.Collections.Generic.List[string]
function Say([string]$text) { $lines.Add($text) | Out-Null; Write-Host $text }

try {
    Say "== 安装 .NET Hosting Bundle $(Get-Date -Format 'HH:mm:ss') =="
    $ancm = 'C:\Program Files\IIS\Asp.Net Core Module\V2\aspnetcorev2.dll'
    if (Test-Path $ancm) {
        Say "AspNetCoreModuleV2 已安装：$ancm"
    } else {
        if (-not (Test-Path $Installer)) { throw "找不到安装包 $Installer" }
        Say '停止 WAS（IIS 安装程序要求）…'
        Say ((& net.exe stop was /y 2>&1 | Out-String).Trim())
        Say '静默安装…'
        $p = Start-Process -FilePath $Installer -ArgumentList @('/install', '/quiet', '/norestart') -Wait -PassThru -WindowStyle Hidden
        Say "安装程序退出码 = $($p.ExitCode)（0 成功 / 3010 成功但需重启）"
        Say ((& net.exe start w3svc 2>&1 | Out-String).Trim())
        Start-Sleep -Seconds 5
    }

    Say '-- 注册检查 --'
    $appcmd = Join-Path $env:windir 'system32\inetsrv\appcmd.exe'
    $modules = (& $appcmd list config /section:system.webServer/globalModules 2>&1 | Out-String)
    $hasV2 = $modules -match 'AspNetCoreModuleV2'
    Say "globalModules 含 AspNetCoreModuleV2 = $hasV2"
    if (-not $hasV2) { Say ($modules -split "`n" | Where-Object { $_ -match 'AspNet' } | Out-String) }

    Say '-- IIS 服务状态 --'
    foreach ($svc in 'W3SVC', 'WAS') {
        $s = Get-Service $svc -ErrorAction SilentlyContinue
        Say ("  {0}: {1}" -f $svc, $(if ($s) { $s.Status } else { '未安装' }))
    }
    Say '-- SharePoint 站点状态 --'
    Import-Module WebAdministration -ErrorAction SilentlyContinue
    Get-WebSite | ForEach-Object { Say ("  [{0}] {1} state={2}" -f $_.Name, $_.PhysicalPath, $_.State) }
} catch {
    Say ("!! 失败：" + $_.Exception.Message)
} finally {
    Say 'done'
    $lines | Set-Content -LiteralPath $LogFile -Encoding UTF8
}
