# SharePoint PowerShell prerequisite check (English-only for GBK-default consoles)
# Output: JSON of environment and Farm probe result

$result = [ordered]@{}
$result.PowerShellVersion = $PSVersionTable.PSVersion.ToString()
$result.PSEdition = $PSVersionTable.PSEdition
$result.Is64BitProcess = [Environment]::Is64BitProcess

try {
    $snapin = Get-PSSnapin -Registered Microsoft.SharePoint.PowerShell -ErrorAction SilentlyContinue
    $result.SharePointSnapinRegistered = $null -ne $snapin
    $result.SharePointSnapinVersion = if ($snapin) { $snapin.Version.ToString() } else { $null }

    if (-not $result.SharePointSnapinRegistered) {
        $result.Status = "Fail"
        $result.Reason = "Snap-in not registered. This host is not joined to a SharePoint Farm."
        $result | ConvertTo-Json -Depth 3
        return
    }

    Add-PSSnapin Microsoft.SharePoint.PowerShell -ErrorAction Stop

    $farm = Get-SPFarm
    $result.FarmBuildVersion = $farm.BuildVersion.ToString()
    $result.WebApplicationCount = @(Get-SPWebApplication).Count
    $result.ContentDatabaseCount = @(Get-SPContentDatabase).Count
    $sample = Get-SPSite -Limit 1 -ErrorAction Stop
    $result.SampleSiteOk = $null -ne $sample
    $result.SampleSiteUrl = if ($sample) { $sample.Url } else { $null }

    $passOk = ($result.PSEdition -eq 'Desktop') -and $result.Is64BitProcess -and $result.SampleSiteOk
    $result.Status = if ($passOk) { "Pass" } else { "Fail" }
} catch {
    $result.Status = "Fail"
    $result.Reason = "SharePoint cmdlet failed: $($_.Exception.Message)"
}

$result | ConvertTo-Json -Depth 3
