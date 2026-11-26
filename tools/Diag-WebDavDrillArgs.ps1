<#
.SYNOPSIS
诊断：在服务器本地用"参数 splat"方式调用 Drill-WebDavOpen.ps1，并打印解析/绑定/执行异常（命令行传参出错时看不到）。
用法：由 Run-OnSharePoint 投送执行；参数从脚本内固定（deep-r2 的 Office 归档文件）。
#>
[CmdletBinding()]
param(
    [string]$FileName = 'deep-office-document.docx',
    [string]$LibraryUrl = 'http://192.0.2.3/sites/ArchTest01/Shared Documents/deep-r2',
    [string]$SiteUrl = 'http://win-0hcos5to4j1/sites/ArchTest01',
    [string]$FolderRel = '/sites/ArchTest01/Shared Documents/deep-r2',
    [string]$ExpectedSha256 = '',
    [Parameter(Mandatory = $true)][string]$Password,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\drill-webdav-deep.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value ("[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m) -Encoding UTF8 } catch { } }
$drill = 'C:\SharePointMonitoring\tools\Drill-WebDavOpen.ps1'
W ("检查脚本存在：{0}" -f (Test-Path -LiteralPath $drill))
try {
    $cmd = Get-Command $drill -ErrorAction Stop
    W ("参数列表：{0}" -f (($cmd.Parameters.Keys | Where-Object { $_ -in @('LibraryUrl','FileName','SiteUrl','ItemServerRelativeUrl','ExpectedSha256','DriveLetter','User','Password','LogPath','Enable') }) -join ', '))
} catch { W ("Get-Command 失败：" + $_.Exception.Message) }
$params = @{
    LibraryUrl = $LibraryUrl; FileName = $FileName; SiteUrl = $SiteUrl
    ItemServerRelativeUrl = ($FolderRel.TrimEnd('/') + '/' + $FileName)
    ExpectedSha256 = $ExpectedSha256; DriveLetter = 'X'
    User = 'CONTOSO\svc-monitoring'; Password = $Password; LogPath = $LogPath
}
W ("调用参数：" + (($params.GetEnumerator() | ForEach-Object { "-$($_.Key)=$($_.Value)" }) -join ' '))
try { & $drill @params } catch { W ("调用异常：" + $_.Exception.Message); W ("  行 {0}" -f $_.InvocationInfo.ScriptLineNumber) }
W 'diag-webdav-drill-done'
