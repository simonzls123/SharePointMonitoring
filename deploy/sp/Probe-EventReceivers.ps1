<#
.SYNOPSIS
查库/网站/站点集上的事件接收器与工作流关联（排查"上传后文件被改写"）。
.NOTES
背景（2026-09-22）：PUT 一个 docx 到 /sites/ArchTest01/Shared Documents 后立刻回读，
长度与 sha 都变了（67745→70405，customXml 变化）——怀疑有事件接收器/工作流/终端加密软件在改写文件。
#>
[CmdletBinding()]
param(
    [string]$SiteUrl = 'http://win-0hcos5to4j1/sites/ArchTest01',
    [string]$LibraryUrl = '/Shared Documents',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\event-receivers.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}
try {
    try { Add-PSSnapin Microsoft.SharePoint.PowerShell -ErrorAction Stop } catch { W ('snapin: ' + $_.Exception.Message) }
    $site = New-Object Microsoft.SharePoint.SPSite($SiteUrl)
    try {
        $web = $site.OpenWeb()
        try {
            $list = $web.GetList($web.Url.TrimEnd('/') + $LibraryUrl)
            W ("库：" + $list.Title)
            W ("--- 列表事件接收器：" + $list.EventReceivers.Count)
            foreach ($er in $list.EventReceivers) { W ("   " + $er.Type + " | " + $er.Class + " | " + $er.Assembly) }
            W ("--- Web 事件接收器：" + $web.EventReceivers.Count)
            foreach ($er in $web.EventReceivers) { W ("   " + $er.Type + " | " + $er.Class + " | " + $er.Assembly) }
            W ("--- 站点集事件接收器：" + $site.EventReceivers.Count)
            foreach ($er in $site.EventReceivers) { W ("   " + $er.Type + " | " + $er.Class + " | " + $er.Assembly) }
            W '--- 列表工作流关联 ---'
            foreach ($wf in $list.WorkflowAssociations) { W ("   " + $wf.Name + " | enabled=" + $wf.Enabled + " | autoStart=" + $wf.AutoStartChange + "/" + $wf.AutoStartCreate) }
            W '--- 服务器端文件处理器/文档转换（可能改写文件）---'
            foreach ($wfa in Get-SPWebApplication) {
                try { W ("   " + $wfa.Url + " | DocumentConversionsEnabled=" + $wfa.DocumentConversionsEnabled + " | LoadBalancer=" + $wfa.DocumentConversionsLoadBalancerUrl) } catch { }
            }
        } finally { $web.Dispose() }
    } finally { $site.Dispose() }
} catch { W ('异常: ' + $_.Exception.Message) }
W 'event-receivers-done'
