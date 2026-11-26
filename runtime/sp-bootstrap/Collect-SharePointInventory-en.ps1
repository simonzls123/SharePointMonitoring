# SharePoint read-only inventory collection (English-only)
# Outputs JSON: webApplications, contentDatabases, siteCollections, healthAnalyzer, timerJobs

[CmdletBinding()]
param([int]$MaxSites = 0)

$ErrorActionPreference = "Continue"
Add-PSSnapin Microsoft.SharePoint.PowerShell -ErrorAction SilentlyContinue

$collected = [ordered]@{
    collectedUtc      = (Get-Date).ToUniversalTime().ToString("o")
    webApplications   = @()
    contentDatabases  = @()
    siteCollections   = @()
    healthAnalyzer    = @()
    timerJobs         = @()
}

try {
    $collected.webApplications = Get-SPWebApplication | ForEach-Object {
        [PSCustomObject]@{
            spId = $_.Id.ToString()
            name = $_.Name
            url  = $_.Url
            applicationPool = $_.ApplicationPool.Name
            maxUploadSize   = $_.MaximumFileSize
        }
    }
} catch { $collected.webApplicationsError = $_.Exception.Message }

try {
    $collected.contentDatabases = Get-SPContentDatabase | ForEach-Object {
        [PSCustomObject]@{
            spId            = $_.Id.ToString()
            dbName          = $_.Name
            sqlServer       = $_.Server
            webApplication  = $_.WebApplication.Url
            currentSiteCount   = $_.CurrentSiteCount
            warningSiteCount   = $_.WarningSiteCount
            maximumSiteCount   = $_.MaximumSiteCount
            status          = $_.Status.ToString()
        }
    }
} catch { $collected.contentDatabasesError = $_.Exception.Message }

try {
    $sites = Get-SPSite -Limit All
    if ($MaxSites -gt 0) { $sites = $sites | Select-Object -First $MaxSites }
    $collected.siteCollections = $sites | ForEach-Object {
        [PSCustomObject]@{
            spId            = $_.Id.ToString()
            url             = $_.Url
            contentDatabase = $_.ContentDatabase.Name
            owner           = if ($_.Owner) { $_.Owner.UserLogin } else { $null }
            storageBytes    = $_.Usage.Storage
            lastContentModifiedDate = $_.LastContentModifiedDate.ToUniversalTime().ToString("o")
            readLocked      = $_.ReadLocked
        }
    }
} catch { $collected.siteCollectionsError = $_.Exception.Message }

try {
    $collected.healthAnalyzer = Get-SPHealthAnalysisRuleReport -ErrorAction SilentlyContinue | Where-Object {
        $_.Severity -in @("Error", "Critical")
    } | ForEach-Object {
        [PSCustomObject]@{
            ruleName    = $_.RuleName
            category    = $_.Category
            severity    = $_.Severity
            status      = $_.Status
            modifiedTime = $_.ModifiedTime
        }
    }
} catch { $collected.healthAnalyzerError = $_.Exception.Message }

try {
    $collected.timerJobs = Get-SPTimerJob | Where-Object { $_.LastRunTime -ne $null } | Select-Object -First 100 | ForEach-Object {
        [PSCustomObject]@{
            jobId         = $_.Id.ToString()
            displayName   = $_.DisplayName
            typeName      = $_.GetType().FullName
            lastRunTime   = $_.LastRunTime.ToUniversalTime().ToString("o")
            isDisabled    = $_.IsDisabled
        }
    }
} catch { $collected.timerJobsError = $_.Exception.Message }

$collected | ConvertTo-Json -Depth 5
