<#
.SYNOPSIS
关键实验：SP2019 的**现代页面**会不会渲染 ScriptLink 自定义操作（决定"不用 SPFx 能不能通吃"）。

.DESCRIPTION
- add   ：把探针 js 放到 16\TEMPLATE\LAYOUTS\，并在指定站点集上注册 ScriptLink 自定义操作
- check ：打印当前注册状态
- remove：移除自定义操作（探针 js 可留着，无害）
探针 js 只写一个全局标记，便于用 HTTP 抓页面验证是否被加载。
#>
[CmdletBinding()]
param(
    [ValidateSet('add', 'check', 'remove')][string]$Action = 'add',
    [Parameter(Mandatory = $true)][string]$SiteUrl,
    [string]$ScriptFileName = 'sp2019-scriptlink-probe.js',
    [string]$ActionName = 'SpsScriptLinkProbe',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\scriptlink-modern.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}
try {
    try { Add-PSSnapin Microsoft.SharePoint.PowerShell -ErrorAction Stop } catch { W ('snapin: ' + $_.Exception.Message) }
    $layouts = 'C:\Program Files\Common Files\Microsoft Shared\Web Server Extensions\16\TEMPLATE\LAYOUTS'
    $jsPath = Join-Path $layouts $ScriptFileName
    $src = "/_layouts/15/$ScriptFileName"

    if ($Action -eq 'add') {
        $content = "/* ScriptLink 现代页面探针：如果现代页面会加载自定义操作脚本，这个标记就会出现在页面里 */`r`nwindow.__spsScriptLinkProbe = 'SPS-SCRIPTLINK-PROBE-2019';`r`n"
        [System.IO.File]::WriteAllText($jsPath, $content, (New-Object System.Text.UTF8Encoding($false)))
        W ("已写探针 js: " + $jsPath)
    }

    $site = New-Object Microsoft.SharePoint.SPSite($SiteUrl)
    try {
        $web = $site.RootWeb
        try {
            foreach ($a in @($web.UserCustomActions | Where-Object { $_.Name -eq $ActionName })) { $a.Delete(); W ("已删除旧操作 " + $a.Name) }
            if ($Action -eq 'add') {
                $ca = $web.UserCustomActions.Add()
                $ca.Name = $ActionName
                $ca.Location = 'ScriptLink'
                $ca.ScriptSrc = $src
                $ca.Sequence = 900
                $ca.Title = 'SPS ScriptLink Probe'
                $ca.Update()
                W ("已注册 ScriptLink：" + $src)
            }
            $web.Update()
            W '--- 当前自定义操作 ---'
            foreach ($a in @($web.UserCustomActions)) { W ("   Name=" + $a.Name + " Location=" + $a.Location + " ScriptSrc=" + $a.ScriptSrc + " Seq=" + $a.Sequence) }
        } finally { $web.Dispose() }
    } finally { $site.Dispose() }
} catch { W ('异常: ' + $_.Exception.Message) }
W 'scriptlink-modern-done'
