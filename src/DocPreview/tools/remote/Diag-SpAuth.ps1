<# 查 SP 站点身份相关事实：站点集管理员、指定账号能否解析、占位内容。 #>
[CmdletBinding()]
param(
    [string]$SiteUrl = 'http://win-0hcos5to4j1/sites/ArchTest01',
    [string]$FileRel = '/sites/ArchTest01/Shared Documents/dp-demo/功能介绍.docx',
    [string[]]$ProbeUsers = @('CONTOSO\svc-monitoring', 'domain\sp.admin', 'WIN-0HCOS5TO4J1\administrator'),
    [string]$LogFile = 'C:\SharePointMonitoring\tools\sp-auth-diag.log'
)
$lines = New-Object System.Collections.Generic.List[string]
function W([string]$m) { $lines.Add($m) | Out-Null; Write-Host $m }
try {
    Add-PSSnapin Microsoft.SharePoint.PowerShell -ErrorAction SilentlyContinue
    $site = New-Object Microsoft.SharePoint.SPSite($SiteUrl)
    $web = $site.OpenWeb()
    W "== 站点 $SiteUrl =="
    W ("站点集管理员：" + (($site.RootWeb.SiteAdministrators | ForEach-Object { $_.LoginName }) -join ', '))
    W ("站点集 Owner：" + $site.Owner.LoginName + "；SecondaryContact：" + $site.SecondaryContact.LoginName)
    W ("Web 当前用户：" + $web.CurrentUser.LoginName)
    W '-- 指定账号能否在本站点解析 --'
    foreach ($u in $ProbeUsers) {
        try { $usr = $web.EnsureUser($u); W ("   {0} → OK  {1}" -f $u, $usr.LoginName) }
        catch { W ("   {0} → 解析失败：{1}" -f $u, $_.Exception.Message) }
    }
    W '-- 占位文件内容 --'
    $f = $web.GetFile($FileRel)
    if ($f.Exists) {
        $bytes = $f.OpenBinary()
        W ("   长度 " + $bytes.Length + " 字节")
        W ([Text.Encoding]::UTF8.GetString($bytes))
    } else { W '   文件不存在' }
} catch { W ("!! " + $_.Exception.Message) } finally {
    W 'diag-sp-auth-done'
    $lines | Set-Content -LiteralPath $LogFile -Encoding UTF8
}
