<#
.SYNOPSIS
Exercise the real IIS directory switch and rollback on a dedicated localhost-only synthetic site.
.DESCRIPTION
Never switches the production site. Does not test SQL migrations or production authentication.
#>
[CmdletBinding()]
param([Parameter(Mandatory)][string]$ToolsDirectory,[Parameter(Mandatory)][string]$ProofRoot,
    [ValidateRange(1024,65535)][int]$Port=59321)
$ErrorActionPreference='Stop'
. (Join-Path $ToolsDirectory 'MonitoringRelease.Common.ps1')
. (Join-Path $ToolsDirectory 'MonitoringRelease.Roles.ps1')
Import-Module WebAdministration
$ProofRoot=[IO.Path]::GetFullPath($ProofRoot)
if(Test-Path -LiteralPath $ProofRoot){throw 'Use a new isolated proof directory'}
if(Get-NetTCPConnection -LocalPort $Port -ErrorAction SilentlyContinue){throw 'Test port is already in use'}
$siteName='SpmReleaseProof-'+[guid]::NewGuid().ToString('N').Substring(0,8)
$poolName=$siteName+'Pool'
$createdSite=$false;$createdPool=$false
$checks=New-Object System.Collections.Generic.List[object]
function Add-Check([string]$name,[bool]$pass,[string]$detail){$checks.Add(@{name=$name;pass=$pass;detail=$detail})}
function Invoke-MonitoringReleaseSchema { } # This test owns only a synthetic IIS site, never a database.
$script:expectedContent='new-release';$script:forceFailure=$false
function Verify-DataPlane($unusedTopology,$unusedNode){
    if($script:forceFailure){return $false}
    for($attempt=0;$attempt -lt 10;$attempt++){
        try{
            $response=Invoke-WebRequest "http://127.0.0.1:$Port/index.html" -UseBasicParsing -TimeoutSec 5
            if($response.Content -match $script:expectedContent){return $true}
        }catch{}
        Start-Sleep -Milliseconds 500
    }
    return $false
}
try {
    New-Item -ItemType Directory -Path $ProofRoot | Out-Null
    $old=Join-Path $ProofRoot 'old';$PackageDir=Join-Path $ProofRoot 'package'
    New-Item -ItemType Directory -Path "$old\wwwroot\hosting","$PackageDir\wwwroot" -Force | Out-Null
    # IIS serves wwwroot via a harmless rewrite-free default document test: root index is also included.
    Set-Content "$old\index.html" '<html>old-release</html>'
    Set-Content "$PackageDir\index.html" '<html>new-release</html>'
    Set-Content "$old\wwwroot\index.html" '<html>old-ui</html>'
    Set-Content "$PackageDir\wwwroot\index.html" '<html>new-ui</html>'
    Set-Content "$old\wwwroot\hosting\proof.txt" 'preserved-addon'
    Set-Content "$old\appsettings.json" '{"proof":"old-config"}'
    Set-Content "$old\appsettings.Production.json" '{"proofOverlay":true}'
    New-WebAppPool -Name $poolName | Out-Null;$createdPool=$true
    Set-ItemProperty "IIS:\AppPools\$poolName" -Name managedRuntimeVersion -Value ''
    New-Website -Name $siteName -Port $Port -IPAddress '127.0.0.1' -PhysicalPath $old -ApplicationPool $poolName | Out-Null;$createdSite=$true
    & icacls $old /grant "IIS AppPool\${poolName}:(OI)(CI)RX" | Out-Null
    $Role='Center';$InstallRoot=$ProofRoot;$Version='proof-1';$ConfigPath=$null
    $statePath=Join-Path $ProofRoot 'state.json'
    $topology=[pscustomobject]@{centerIis=[pscustomobject]@{siteName=$siteName;poolName=$poolName;enableWindowsAuthentication=$false;preserveWebPaths=@('hosting')};centerBaseUrl="http://127.0.0.1:$Port"}
    $node=[pscustomobject]@{name=$env:COMPUTERNAME}
    Invoke-CenterSwitch
    $new=Join-Path $ProofRoot 'releases\Center\proof-1'
    if((Get-Website -Name $siteName).PhysicalPath -ne $new){throw 'IIS path did not switch'}
    $windowsAuth=(Get-WebConfigurationProperty -PSPath 'MACHINE/WEBROOT/APPHOST' -Location $siteName -Filter 'system.webServer/security/authentication/windowsAuthentication' -Name enabled).Value
    $anonymousAuth=(Get-WebConfigurationProperty -PSPath 'MACHINE/WEBROOT/APPHOST' -Location $siteName -Filter 'system.webServer/security/authentication/anonymousAuthentication' -Name enabled).Value
    if($windowsAuth){throw 'Windows authentication was not disabled'}
    if(-not $anonymousAuth){throw 'Anonymous authentication was not enabled'}
    if((Get-Content "$new\wwwroot\index.html" -Raw) -notmatch 'new-ui'){throw 'New UI was overwritten'}
    if(-not (Test-Path "$new\wwwroot\hosting\proof.txt") -or -not (Test-Path "$new\appsettings.Production.json")){throw 'Preserved content/configuration lost'}
    Add-Check 'real_iis_upgrade' $true 'New page served, new UI retained, overlay and add-on preserved'
    $script:expectedContent='old-release'
    Invoke-MonitoringRollback
    if((Get-Website -Name $siteName).PhysicalPath -ne $old){throw 'Rollback path mismatch'}
    Add-Check 'real_iis_explicit_rollback' $true 'Previous page served from previous directory'
    $Version='proof-failure';$script:forceFailure=$true;$failed=$false
    try{Invoke-CenterSwitch}catch{$failed=$true}
    if(-not $failed -or (Get-Website -Name $siteName).PhysicalPath -ne $old){throw 'Failed release did not restore previous path'}
    $script:forceFailure=$false
    if(-not (Verify-DataPlane $topology $node)){throw 'Previous site not healthy after automatic rollback'}
    Add-Check 'real_iis_automatic_rollback' $true 'Injected verification failure restored previous page'
    @{machine=$env:COMPUTERNAME;pass=$true;checks=$checks.ToArray();limitation='Synthetic localhost IIS only; not a production deployment'} | ConvertTo-Json -Depth 7 | Set-Content "$ProofRoot\run.json" -Encoding UTF8
}catch{
    if(Test-Path $ProofRoot){@{machine=$env:COMPUTERNAME;pass=$false;error=$_.Exception.Message;checks=$checks.ToArray()} | ConvertTo-Json -Depth 7 | Set-Content "$ProofRoot\run.json" -Encoding UTF8}
    throw
}finally{
    # Exact objects created by this invocation only; no production site or pool is stopped.
    if($createdSite){Remove-Website -Name $siteName}
    if($createdPool){Remove-WebAppPool -Name $poolName}
}
