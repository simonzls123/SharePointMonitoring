<# Synthetic scheduled-task upgrade and rollback; never modifies the real AccessCollector task. #>
[CmdletBinding()]
param([Parameter(Mandatory)][string]$ToolsDirectory,[Parameter(Mandatory)][string]$ProofRoot,
    [string]$TaskUserName,[string]$PasswordEnv='SPM_FARM_PROOF_PASSWORD')
$ErrorActionPreference='Stop'
. (Join-Path $ToolsDirectory 'MonitoringRelease.Common.ps1')
. (Join-Path $ToolsDirectory 'MonitoringRelease.Roles.ps1')
$ProofRoot=[IO.Path]::GetFullPath($ProofRoot)
if(Test-Path -LiteralPath $ProofRoot){throw 'Use a new proof directory'}
$taskName='SpmFarmProof-'+[guid]::NewGuid().ToString('N').Substring(0,8)
$created=$false;$checks=New-Object System.Collections.Generic.List[object]
function Add-Check([string]$name,[bool]$pass,[string]$detail){$checks.Add(@{name=$name;pass=$pass;detail=$detail})}
function Read-ServicePassword([string]$envName,[string]$account) {
    if (-not $TaskUserName) { throw 'SYSTEM upgrade unexpectedly requested a password' }
    $value=[Environment]::GetEnvironmentVariable($envName)
    if (-not $value) { throw 'Domain task proof requires the password environment variable' }
    return $value
}
$script:forceFailure=$false
function Verify-DataPlane($unusedTopology,$unusedNode){
    if($script:forceFailure){return $false}
    $action=(Get-ScheduledTask -TaskName $taskName -TaskPath '\').Actions[0]
    $marker=Join-Path (Split-Path -Parent $action.Execute) 'ran.txt'
    for($attempt=0;$attempt -lt 30;$attempt++){
        if((Test-Path $marker) -and (Get-Item $marker).LastWriteTimeUtc -ge $script:verifySinceUtc){return $true}
        Start-Sleep -Milliseconds 500
    }
    return $false
}
try {
    $old=Join-Path $ProofRoot 'old';$PackageDir=Join-Path $ProofRoot 'package'
    New-Item -ItemType Directory -Path $old,$PackageDir -Force | Out-Null
    $source=@'
using System;
using System.IO;
using System.Threading;
class TaskProof {
 static void Main() {
  File.AppendAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"ran.txt"),DateTime.UtcNow.ToString("o")+Environment.NewLine);
  Thread.Sleep(200);
 }
}
'@
    $code=Join-Path $ProofRoot 'TaskProof.cs';Set-Content -LiteralPath $code -Value $source -Encoding UTF8
    & "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /optimize+ "/out:$PackageDir\Access.Collector.exe" $code
    if($LASTEXITCODE -ne 0){throw 'Synthetic task compile failed'}
    Copy-Item "$PackageDir\Access.Collector.exe" $old
    Set-Content "$old\accesscollector.config.json" '{"proof":"preserve"}'
    $action=New-ScheduledTaskAction -Execute "$old\Access.Collector.exe" -Argument '--console --once' -WorkingDirectory $old
    $principal=New-ScheduledTaskPrincipal -UserId SYSTEM -LogonType ServiceAccount -RunLevel Highest
    $settings=New-ScheduledTaskSettingsSet -MultipleInstances IgnoreNew
    if ($TaskUserName) {
        $password=Read-ServicePassword $PasswordEnv $TaskUserName
        Register-ScheduledTask -TaskName $taskName -TaskPath '\' -Action $action -User $TaskUserName -Password $password -RunLevel Highest -Settings $settings | Out-Null
        $password=$null
    } else {
        Register-ScheduledTask -TaskName $taskName -TaskPath '\' -Action $action -Principal $principal -Settings $settings | Out-Null
    }
    $created=$true
    $Role='FarmInventory';$Version='proof-1';$InstallRoot=$ProofRoot;$ConfigPath=$null;$VerifyTimeoutSeconds=15
    $statePath=Join-Path $ProofRoot 'state.json'
    $topology=[pscustomobject]@{farmTaskName=$taskName;serviceAccount=@{username=$TaskUserName;passwordEnv=$PasswordEnv}};$node=[pscustomobject]@{name=$env:COMPUTERNAME}
    Invoke-FarmSwitch
    if((Get-ScheduledTask -TaskName $taskName).Actions[0].Execute -ne "$ProofRoot\releases\FarmInventory\proof-1\Access.Collector.exe"){throw 'Farm action did not switch'}
    Add-Check 'real_task_upgrade' $true 'New executable ran under existing task principal'
    Invoke-MonitoringRollback
    if((Get-ScheduledTask -TaskName $taskName).Actions[0].Execute -ne "$old\Access.Collector.exe"){throw 'Farm rollback action mismatch'}
    Add-Check 'real_task_explicit_rollback' $true 'Previous executable ran again'
    $Version='proof-failure';$script:forceFailure=$true;$failed=$false
    try{Invoke-FarmSwitch}catch{$failed=$true}
    if(-not $failed -or (Get-ScheduledTask -TaskName $taskName).Actions[0].Execute -ne "$old\Access.Collector.exe"){throw 'Automatic Farm rollback failed'}
    $script:forceFailure=$false
    if(-not (Verify-DataPlane $topology $node)){throw 'Previous task did not run after automatic rollback'}
    Add-Check 'real_task_automatic_rollback' $true 'Injected verification failure restored and ran previous task'
    @{machine=$env:COMPUTERNAME;pass=$true;checks=$checks.ToArray();principalMode=$(if($TaskUserName){'Password'}else{'ServiceAccount'});limitation='Synthetic task executable; not SharePoint SOM acceptance'} | ConvertTo-Json -Depth 7 | Set-Content "$ProofRoot\run.json" -Encoding UTF8
}catch{
    if(Test-Path $ProofRoot){@{machine=$env:COMPUTERNAME;pass=$false;error=$_.Exception.Message;checks=$checks.ToArray()} | ConvertTo-Json -Depth 7 | Set-Content "$ProofRoot\run.json" -Encoding UTF8}
    throw
}finally{
    if($created){Stop-ScheduledTask -TaskName $taskName -TaskPath '\' -ErrorAction SilentlyContinue;Unregister-ScheduledTask -TaskName $taskName -TaskPath '\' -Confirm:$false}
}
