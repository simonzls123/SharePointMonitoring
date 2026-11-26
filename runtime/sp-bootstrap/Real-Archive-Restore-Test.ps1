# Real SharePoint archive + restore end-to-end test on a SP 2019 Farm server.
# Uses Microsoft.SharePoint Server Object Model (Snap-in) to:
#   1. Upload a test file to a real SP document library
#   2. Read the file stream from SharePoint (the same API a C# SOM gateway would use)
#   3. Stream-copy to NAS archive storage with SHA256
#   4. Create a placeholder shortcut item with metadata
#   5. Delete the source file
#   6. Restore the file by writing the archived bytes back to SP
#   7. Verify SHA256 round-trip
#
# All steps mirror the C# ArchiveJobRunner / RestoreJobRunner business logic.
# Outputs JSON summary to results\04-archive-test.json

[CmdletBinding()]
param(
    [string]$SiteUrl = "http://192.0.2.2",
    [string]$LibraryName = "Documents",
    [string]$ShareRoot = "C:\Users\User\Documents\sharefolder",
    [string]$ArchiveStore = "C:\Users\User\Documents\sharefolder\archive-store"
)

$ErrorActionPreference = "Continue"
Add-PSSnapin Microsoft.SharePoint.PowerShell -ErrorAction SilentlyContinue

$results = Join-Path $ShareRoot "results"
New-Item $results -ItemType Directory -Force | Out-Null
New-Item $ArchiveStore -ItemType Directory -Force | Out-Null

$report = [ordered]@{
    siteUrl = $SiteUrl
    libraryName = $LibraryName
    archiveStore = $ArchiveStore
    startedUtc = (Get-Date).ToUniversalTime().ToString("o")
    steps = @()
}

function AddStep($name, $ok, $detail) {
    $report.steps += [PSCustomObject]@{ name = $name; ok = $ok; detail = $detail; atUtc = (Get-Date).ToUniversalTime().ToString("o") }
    Write-Host "[$(if($ok){'OK'}else{'FAIL'})] $name - $detail"
}

function ComputeSha256([byte[]]$bytes) {
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try { return ($sha.ComputeHash($bytes) | ForEach-Object { $_.ToString("x2") }) -join "" }
    finally { $sha.Dispose() }
}

function ComputeFileSha256([string]$path) {
    $fs = [System.IO.File]::OpenRead($path)
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try {
        $bytes = $sha.ComputeHash($fs)
        return ($bytes | ForEach-Object { $_.ToString("x2") }) -join ""
    } finally { $sha.Dispose(); $fs.Dispose() }
}

try {
    # ===== Step 0: open Site/Web =====
    $site = Get-SPSite $SiteUrl -ErrorAction Stop
    $web = $site.RootWeb
    AddStep "OpenWeb" $true "Site=$($site.Url), Web=$($web.Url)"

    # 用 foreach 强制枚举（SPListCollection pipe 在某些版本不工作）
    $list = $null
    $diagnostics = @()
    foreach ($l in $web.Lists) {
        $diagnostics += "$($l.RootFolder.ServerRelativeUrl)|BT=$([int]$l.BaseTemplate)|H=$($l.Hidden)|N=$($l.ItemCount)"
        if ([int]$l.BaseTemplate -ne 101) { continue }
        $sru = $l.RootFolder.ServerRelativeUrl
        if (($sru -like "*/Documents") -or ($sru -like "*/Shared Documents")) {
            $list = $l
            break
        }
    }
    if (-not $list) {
        # fallback: 第一个 BaseTemplate=101 非系统库
        foreach ($l in $web.Lists) {
            if ([int]$l.BaseTemplate -ne 101) { continue }
            $sru = $l.RootFolder.ServerRelativeUrl
            if ($sru -notlike "*_catalogs*" -and $sru -notlike "*FormServerTemplates*" -and $sru -notlike "*Style Library*") {
                $list = $l; break
            }
        }
    }
    if (-not $list) {
        AddStep "DiagnosticDump" $false ($diagnostics -join " ;; ")
        throw "No document library found"
    }
    $LibraryName = $list.Title
    AddStep "OpenLibrary" $true ("BaseTemplate=" + [int]$list.BaseTemplate + " Url=" + $list.RootFolder.ServerRelativeUrl + " ItemCount=" + $list.ItemCount)

    # ===== Step 1: upload test file =====
    $testContent = "SharePoint archive end-to-end test - $((Get-Date).ToString('o')) - " + ("x" * 200)
    $testBytes = [System.Text.Encoding]::UTF8.GetBytes($testContent)
    $expectedSha = ComputeSha256 $testBytes
    $fileName = "archive-test-$([Guid]::NewGuid().ToString('N').Substring(0,8)).txt"
    $folder = $list.RootFolder
    $uploadedFile = $folder.Files.Add($fileName, $testBytes, $true)
    $web.Update()

    $sourceSru = $uploadedFile.ServerRelativeUrl
    AddStep "Upload" $true "File=$sourceSru, Size=$($testBytes.Length), Expected SHA256=$($expectedSha.Substring(0,16))..."

    # ===== Step 2: read file stream from SharePoint (SOM) =====
    # Refresh file reference
    $file = $web.GetFile($sourceSru)
    if (-not $file.Exists) { throw "Just-uploaded file not found via SOM" }

    $stream = $file.OpenBinaryStream()
    try {
        $ms = New-Object System.IO.MemoryStream
        $buf = New-Object byte[] 65536
        while (($n = $stream.Read($buf, 0, $buf.Length)) -gt 0) { $ms.Write($buf, 0, $n) }
        $readBytes = $ms.ToArray()
    } finally { $stream.Close() }
    $readSha = ComputeSha256 $readBytes
    AddStep "ReadFromSP" ($readSha -eq $expectedSha) "Bytes=$($readBytes.Length), SHA256=$($readSha.Substring(0,16))..."

    # ===== Step 3: stream to archive storage + verify =====
    $archiveId = "ARC-REAL-" + (Get-Date).ToString("yyyyMMddHHmmss")
    $stagingPath = Join-Path $ArchiveStore "$archiveId.staging"
    $finalPath = Join-Path $ArchiveStore "$archiveId.bin"
    $manifestPath = Join-Path $ArchiveStore "$archiveId.json"

    [System.IO.File]::WriteAllBytes($stagingPath, $readBytes)
    Move-Item $stagingPath $finalPath -Force
    $diskSha = ComputeFileSha256 $finalPath
    AddStep "WriteAndCommitNas" ($diskSha -eq $expectedSha) "Path=$finalPath, SHA256=$($diskSha.Substring(0,16))..."

    # Manifest (matches C# Archive.Core.Models.Manifest layout)
    $manifest = [ordered]@{
        archiveId = $archiveId
        farmId = "SP2019-FARM-01"
        siteUrl = $site.Url
        webId = $web.ID.ToString()
        listId = $list.ID.ToString()
        itemId = $file.Item.ID
        fileUniqueId = $file.UniqueId.ToString()
        originalServerRelativeUrl = $sourceSru
        fileName = $fileName
        length = $readBytes.Length
        sha256 = $diskSha
        storagePath = $finalPath
        status = "Archived"
        archivedUtc = (Get-Date).ToUniversalTime().ToString("o")
    }
    $manifest | ConvertTo-Json | Out-File $manifestPath -Encoding UTF8
    AddStep "WriteManifest" (Test-Path $manifestPath) "ManifestPath=$manifestPath"

    # ===== Step 4: create placeholder shortcut item in SP library =====
    # In real production this would be a Link item via SPListItem.ContentType. For this PoC we use a Link to a Document content type.
    $shortcutName = "$fileName.url"
    $restoreUrl = "http://monitor.contoso.local/archive/restore?archiveId=$archiveId"
    $shortcutContent = "[InternetShortcut]`r`nURL=$restoreUrl`r`n; Archived=$($manifest.archivedUtc)`r`n; ArchiveId=$archiveId`r`n; OriginalSize=$($readBytes.Length)`r`n; SHA256=$($diskSha)`r`n"
    $shortcutBytes = [System.Text.Encoding]::UTF8.GetBytes($shortcutContent)
    $shortcutFile = $folder.Files.Add($shortcutName, $shortcutBytes, $true)
    $web.Update()
    $shortcutSru = $shortcutFile.ServerRelativeUrl
    AddStep "CreateShortcut" $shortcutFile.Exists "ShortcutUrl=$shortcutSru"

    # ===== Step 5: delete source file (only after shortcut is created) =====
    $deletedFile = $web.GetFile($sourceSru)
    $deletedFile.Delete()
    $web.Update()
    $stillExists = ($web.GetFile($sourceSru)).Exists
    AddStep "DeleteSource" (-not $stillExists) "Source $sourceSru exists=$stillExists"

    # ===== Step 6: simulate restore =====
    # Re-read archived bytes and SHA256 verify
    $restoreBytes = [System.IO.File]::ReadAllBytes($finalPath)
    $restoreSha = ComputeSha256 $restoreBytes
    if ($restoreSha -ne $diskSha) { throw "Archive integrity check failed" }
    AddStep "VerifyArchive" $true "Restore SHA256=$($restoreSha.Substring(0,16))..."

    # Conflict mode = Rename if source path occupied (shortcut .url has different name so original path is free)
    $restoredFile = $folder.Files.Add($fileName, $restoreBytes, $true)
    $web.Update()
    $restoredSru = $restoredFile.ServerRelativeUrl
    AddStep "WriteBackToSP" $restoredFile.Exists "Restored to $restoredSru"

    # ===== Step 7: round-trip verification =====
    $verify = $web.GetFile($restoredSru)
    $vStream = $verify.OpenBinaryStream()
    try {
        $vms = New-Object System.IO.MemoryStream
        $vbuf = New-Object byte[] 65536
        while (($n = $vStream.Read($vbuf, 0, $vbuf.Length)) -gt 0) { $vms.Write($vbuf, 0, $n) }
        $finalBytes = $vms.ToArray()
    } finally { $vStream.Close() }
    $finalSha = ComputeSha256 $finalBytes
    AddStep "RoundTripVerify" ($finalSha -eq $expectedSha) "Final SHA256=$($finalSha.Substring(0,16))..."

    # ===== Step 8: remove shortcut (post-restore cleanup) =====
    try {
        $sc = $web.GetFile($shortcutSru)
        if ($sc.Exists) { $sc.Delete(); $web.Update() }
        AddStep "CleanupShortcut" $true "Removed shortcut"
    } catch {
        AddStep "CleanupShortcut" $false $_.Exception.Message
    }

    $report.status = "Success"
    $report.archiveId = $archiveId
} catch {
    $report.status = "Failed"
    $report.error = $_.Exception.Message
    AddStep "FATAL" $false $_.Exception.Message
} finally {
    if ($web) { $web.Dispose() }
    if ($site) { $site.Dispose() }
}

$report.finishedUtc = (Get-Date).ToUniversalTime().ToString("o")
$report | ConvertTo-Json -Depth 5 | Out-File (Join-Path $results "04-archive-test.json") -Encoding UTF8
Write-Host ""
Write-Host "=== FINAL STATUS: $($report.status) ==="
