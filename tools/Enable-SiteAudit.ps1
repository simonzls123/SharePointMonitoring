# 在指定站点集开启 SharePoint 审计（PRD v3 R3：SPAudit 源的前置条件）。ASCII-only，服务器侧执行。
param(
    [string[]]$SiteUrls = @('http://win-0hcos5to4j1/sites/ArchTest01'),
    [string]$LogPath = 'C:\SharePointMonitoring\tools\enable-audit.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}
try { Add-PSSnapin Microsoft.SharePoint.PowerShell -ErrorAction SilentlyContinue } catch { }

foreach ($url in $SiteUrls) {
    try {
        $site = New-Object Microsoft.SharePoint.SPSite($url)
        $mask = [Microsoft.SharePoint.SPAuditMaskType]::View -bor
                [Microsoft.SharePoint.SPAuditMaskType]::Update -bor
                [Microsoft.SharePoint.SPAuditMaskType]::Delete -bor
                [Microsoft.SharePoint.SPAuditMaskType]::CheckOut -bor
                [Microsoft.SharePoint.SPAuditMaskType]::CheckIn -bor
                [Microsoft.SharePoint.SPAuditMaskType]::Move -bor
                [Microsoft.SharePoint.SPAuditMaskType]::Copy -bor
                [Microsoft.SharePoint.SPAuditMaskType]::SecRoleBindUpdate
        $site.Audit.AuditFlags = $mask
        $site.Audit.Update()
        W ("{0} 审计已开启，AuditFlags={1}" -f $url, $site.Audit.AuditFlags)

        $web = $site.OpenWeb()
        $list = $null
        foreach ($l in $web.Lists) { if ($l.BaseType -eq 'DocumentLibrary' -and -not $l.Hidden) { $list = $l; break } }
        if ($list) {
            $probeName = 'audit-probe.txt'
            $probe = $list.RootFolder.Files | Where-Object { $_.Name -eq $probeName } | Select-Object -First 1
            if (-not $probe) {
                $bytes = [System.Text.Encoding]::UTF8.GetBytes('audit probe ' + (Get-Date -Format o))
                $probe = $list.RootFolder.Files.Add($probeName, $bytes, $true)
                W ("已上传探针文件：{0}" -f $probe.ServerRelativeUrl)
            } else {
                W ("探针文件已存在：{0}" -f $probe.ServerRelativeUrl)
            }
            try {
                $stream = $probe.OpenBinaryStream()
                $stream.Close()
                W '已读取探针文件（应产生 View 审计）'
            } catch { W ("读取探针失败：" + $_.Exception.Message) }
        }
        $web.Dispose()
        $site.Dispose()
    } catch { W ("{0} 开启审计失败：{1}" -f $url, $_.Exception.Message) }
}
W 'done'
