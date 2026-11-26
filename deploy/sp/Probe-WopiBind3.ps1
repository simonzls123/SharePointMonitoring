<#
.SYNOPSIS
WOPI 绑定第三轮：用"最简写法"判断 SP 到底认不认我们的 discovery。
.DESCRIPTION
依次尝试：
  1) 最简：New-SPWOPIBinding -ServerName X -AllowHTTP        （文档示例写法，绑 discovery 里所有动作）
  2) 带应用：-Application Word -Action view -Extension .docx
  3) 只动作+扩展：-Action view -Extension .docx
  4) 冷门扩展：-Action view -Extension .dotx
然后打印绑定清单并全部还原。
#>
[CmdletBinding()]
param(
    [string]$WopiServer = '192.0.2.3',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\wopi-bind3.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}
function TryBind([string]$label, [scriptblock]$action) {
    W ("--- " + $label)
    try {
        $out = & $action 2>&1
        $text = (($out | Out-String) -replace '\s+', ' ').Trim()
        W ("   成功：" + $(if ($text) { $text.Substring(0, [Math]::Min(300, $text.Length)) } else { '(无输出)' }))
    } catch { W ("   失败：" + $_.Exception.Message) }
}
try {
    try { Add-PSSnapin Microsoft.SharePoint.PowerShell -ErrorAction Stop } catch { W ('snapin: ' + $_.Exception.Message) }
    Set-SPWOPIZone -Zone 'internal-http' -Confirm:$false | Out-Null
    W ("0) 绑定 " + @(Get-SPWOPIBinding).Count + " 条；区=" + (Get-SPWOPIZone))

    TryBind "1) 最简：New-SPWOPIBinding -ServerName $WopiServer -AllowHTTP" { New-SPWOPIBinding -ServerName $WopiServer -AllowHTTP -Confirm:$false }
    TryBind "2) -Application Word -Action view -Extension .docx" { New-SPWOPIBinding -ServerName $WopiServer -AllowHTTP -Application 'Word' -Action view -Extension '.docx' -Confirm:$false }
    TryBind "3) -Action view -Extension .docx" { New-SPWOPIBinding -ServerName $WopiServer -AllowHTTP -Action view -Extension '.docx' -Confirm:$false }
    TryBind "4) -Action view -Extension .dotx（冷门）" { New-SPWOPIBinding -ServerName $WopiServer -AllowHTTP -Action view -Extension '.dotx' -Confirm:$false }

    W '5) 绑定清单：'
    foreach ($b in @(Get-SPWOPIBinding)) {
        W ("   Action=" + $b.Action + " | Extension=" + $b.Extension + " | ProgId=" + $b.ProgId + " | Server=" + $b.ServerName)
    }

    W '6) 还原（删除绑定 + 区恢复 internal-https）'
    try { Remove-SPWOPIBinding -All -Confirm:$false -ErrorAction Continue | Out-Null } catch { W ('   Remove -All：' + $_.Exception.Message) }
    W ("   绑定数 = " + @(Get-SPWOPIBinding).Count)
    Set-SPWOPIZone -Zone 'internal-https' -Confirm:$false | Out-Null
    W ("   区 = " + (Get-SPWOPIZone))
} catch { W ('未捕获异常: ' + $_.Exception.Message) }
W 'wopi-bind3-done'
