<#
.SYNOPSIS
WOPI 绑定机制实测（第二轮）：带上 WOPI 区切换，验证"先把我们绑成 view 查看器"是否可行 + 排他规则。

.DESCRIPTION
第一轮结论：discovery 缺 <proof-key> 时 SP 直接报"XML 无效"（已修）；补上后报"没有任何输入"，
怀疑与农场 WOPI 区（默认 internal-https）和 discovery 的 net-zone（internal-http）不一致有关。
本轮：切到 internal-http → 试绑 → 记录 → 全部还原（删除绑定 + 区恢复 internal-https）。
只使用 .dotx/.ppsx 这类冷门扩展名，不影响 docx/xlsx/pptx。
#>
[CmdletBinding()]
param(
    [string]$WopiServer = '192.0.2.3',
    [string]$WopiServer2 = '127.0.0.1',
    [string]$Zone = 'internal-http',
    [string]$OriginalZone = 'internal-https',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\wopi-coexist2.log'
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
        W ("   成功。输出：" + $text.Substring(0, [Math]::Min(200, $text.Length)))
    } catch {
        W ("   失败：" + $_.Exception.Message)
    }
}
try {
    try { Add-PSSnapin Microsoft.SharePoint.PowerShell -ErrorAction Stop } catch { W ('snapin: ' + $_.Exception.Message) }
    W ("0) 现状：绑定 " + @(Get-SPWOPIBinding).Count + " 条；区=" + (Get-SPWOPIZone))

    W ("A) 切换 WOPI 区 → " + $Zone)
    Set-SPWOPIZone -Zone $Zone -Confirm:$false | Out-Null
    W ("   现在区=" + (Get-SPWOPIZone))

    TryBind "1) 绑 .dotx + view → $WopiServer" { New-SPWOPIBinding -ServerName $WopiServer -AllowHTTP -Action view -Extension '.dotx' -Confirm:$false }
    TryBind "2) 同 server 再绑一次 .dotx + view（预期失败：已存在）" { New-SPWOPIBinding -ServerName $WopiServer -AllowHTTP -Action view -Extension '.dotx' -Confirm:$false }
    TryBind "2b) 换个 server($WopiServer2) 绑同一 .dotx + view（跨应用是否互斥）" { New-SPWOPIBinding -ServerName $WopiServer2 -AllowHTTP -Action view -Extension '.dotx' -Confirm:$false }
    TryBind "3) 同扩展名不同动作：.dotx + edit（我们的 discovery 没声明 edit）" { New-SPWOPIBinding -ServerName $WopiServer -AllowHTTP -Action edit -Extension '.dotx' -Confirm:$false }
    TryBind "4) 不同扩展名：.ppsx + view" { New-SPWOPIBinding -ServerName $WopiServer -AllowHTTP -Action view -Extension '.ppsx' -Confirm:$false }

    W '5) 当前绑定清单：'
    foreach ($b in @(Get-SPWOPIBinding)) {
        W ("   Action=" + $b.Action + " | Extension=" + $b.Extension + " | ProgId=" + $b.ProgId + " | Server=" + $b.ServerName)
    }

    W '6) 清理（还原现场）'
    foreach ($srv in @($WopiServer, $WopiServer2)) {
        try { Remove-SPWOPIBinding -Server $srv -Confirm:$false -ErrorAction Continue | Out-Null } catch { W ("   Remove " + $srv + "：" + $_.Exception.Message) }
    }
    foreach ($ext in @('.dotx', '.ppsx')) {
        foreach ($act in @('view', 'edit')) {
            try { Remove-SPWOPIBinding -Extension $ext -Action $act -Confirm:$false -ErrorAction SilentlyContinue | Out-Null } catch { }
        }
    }
    W ("   删完绑定数 = " + @(Get-SPWOPIBinding).Count)
    Set-SPWOPIZone -Zone $OriginalZone -Confirm:$false | Out-Null
    W ("   区已恢复 = " + (Get-SPWOPIZone))
} catch { W ('未捕获异常: ' + $_.Exception.Message) }
W 'wopi-coexist2-done'
