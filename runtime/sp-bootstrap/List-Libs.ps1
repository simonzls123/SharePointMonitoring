# Diagnostic: enumerate lists with BaseTemplate and Hidden flag
Add-PSSnapin Microsoft.SharePoint.PowerShell -ErrorAction SilentlyContinue

$result = @()
foreach ($siteUrl in @("http://192.0.2.2", "http://192.0.2.2/sites/ddd", "http://192.0.2.2/sites/sss")) {
    try {
        $site = Get-SPSite $siteUrl
        $web = $site.RootWeb
        foreach ($l in $web.Lists) {
            $result += [PSCustomObject]@{
                SiteUrl = $siteUrl
                ListTitle = $l.Title
                BaseTemplate = [int]$l.BaseTemplate
                BaseType = [int]$l.BaseType
                Hidden = $l.Hidden
                ItemCount = $l.ItemCount
                ServerRelativeUrl = $l.RootFolder.ServerRelativeUrl
            }
        }
        $web.Dispose(); $site.Dispose()
    } catch {
        $result += [PSCustomObject]@{ SiteUrl = $siteUrl; Error = $_.Exception.Message }
    }
}
$result | ConvertTo-Json -Depth 3
