# Creates/ensures multiple archive test site collections on the SharePoint server (ASCII-only: PS5.1 safe).
# Runs ON the SharePoint server (see tools/Run-OnSharePoint.ps1). Idempotent.
param(
    [string]$ReferencePath = '/sites/IncSyncSrcSite',
    [string]$Prefix = 'ArchTest',
    [int]$Count = 3,
    [int]$SmallMb = 2,
    [int]$MidMb = 10,
    [int]$BigMb = 30,
    # 农场语言：中文农场为 2052；英文为 1033（实测 1033 会报"服务器不支持该语言"）
    [uint32]$Lcid = 2052,
    [string]$OwnerAlias = 'CONTOSO\svc-monitoring',
    [string]$OwnerEmail = 'operator@example.invalid',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\arch-test-sites.log'
)

$ErrorActionPreference = 'Continue'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}

W "==== ensure archive test sites: Prefix=$Prefix Count=$Count ===="
try { Add-PSSnapin Microsoft.SharePoint.PowerShell -ErrorAction SilentlyContinue } catch { }

# --- locate web application containing the reference site (SOM, no cmdlets) ---
$svc = [Microsoft.SharePoint.Administration.SPWebService]::ContentService
$apps = @($svc.WebApplications)
W ("web applications: " + (($apps | ForEach-Object { $_.Url }) -join ' , '))

$target = $null
foreach ($a in $apps) {
    try {
        foreach ($s in $a.Sites) {
            if ($s.Url -like "*$ReferencePath") { $target = $a; break }
        }
    } catch { W ("enumerate sites failed for " + $a.Url + " : " + $_.Exception.Message) }
    if ($target) { break }
}
if (-not $target) { W "FATAL: reference site not found in any web application"; exit 2 }
W ("target web application: " + $target.Url)

for ($i = 1; $i -le $Count; $i++) {
    $name = '{0}{1:D2}' -f $Prefix, $i
    $url = $target.Url.TrimEnd('/') + '/sites/' + $name
    $site = $null
    try { $site = New-Object Microsoft.SharePoint.SPSite($url); W "exists: $url" }
    catch {
        try {
            # 真实签名（实测枚举）：Add(siteUrl, title, description, uint nLCID, webTemplate, ownerLogin, ownerName, ownerEmail)
            $site = $target.Sites.Add($url, $name, 'Archive Agent multi-site test', $Lcid, 'STS#0', $OwnerAlias, 'Administrator', $OwnerEmail)
            W "created: $url"
        } catch { W ("create FAILED " + $url + " : " + $_.Exception.Message); continue }
    }

    try {
        $web = $site.OpenWeb()
        # 选默认文档库（中文 STS#0 的首个非隐藏库是"表单模板"——系统库，不能放测试文档）
        $lib = $null
        $preferred = @('文档', 'Documents', 'Shared Documents', '共享文档', '文档库')
        foreach ($l in $web.Lists) {
            if ($l.BaseType -ne 'DocumentLibrary' -or $l.Hidden) { continue }
            if ($preferred -contains $l.Title) { $lib = $l; break }
        }
        if (-not $lib) {
            foreach ($l in $web.Lists) { if ($l.BaseType -eq 'DocumentLibrary' -and -not $l.Hidden) { $lib = $l; break } }
        }
        if (-not $lib) {
            $id = $web.Lists.Add('ArchDocs', 'Archive test documents', [Microsoft.SharePoint.SPListTemplateType]::DocumentLibrary)
            $web.Update(); $lib = $web.Lists[$id]; W "created library: ArchDocs"
        }
        # 清理上一次误放进系统库（表单模板等）的测试文件
        foreach ($other in $web.Lists) {
            if ($other.BaseType -ne 'DocumentLibrary' -or $other.ID -eq $lib.ID) { continue }
            foreach ($of in @($other.RootFolder.Files)) {
                if ($of.Name -like 'arch-*.bin') { $of.Delete(); W ("  removed misplaced file: " + $other.Title + "/" + $of.Name) }
            }
        }
        $files = @(
            @{ Name = "arch-small-$name.bin"; Mb = $SmallMb },
            @{ Name = "arch-mid-$name.bin";   Mb = $MidMb },
            @{ Name = "arch-big-$name.bin";   Mb = $BigMb }
        )
        $added = 0
        foreach ($f in $files) {
            $exists = $false
            foreach ($ef in $lib.RootFolder.Files) { if ($ef.Name -eq $f.Name) { $exists = $true; break } }
            if ($exists) { continue }
            $bytes = New-Object byte[] ($f.Mb * 1MB)
            (New-Object Random 42).NextBytes($bytes)
            [void]$lib.RootFolder.Files.Add($f.Name, $bytes, $true)
            $added++
        }
        $total = 0; foreach ($x in $lib.RootFolder.Files) { $total++ }
        W ("  {0}: library={1} added={2} files={3}" -f $url, $lib.Title, $added, $total)
        $web.Dispose()
    } catch { W ("upload FAILED " + $url + " : " + $_.Exception.Message) }
    if ($site) { $site.Dispose() }
}
W "==== done ===="
