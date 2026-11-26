<#
.SYNOPSIS
实测 SharePoint 的 WOPI 绑定粒度：同一扩展名能否绑两个应用、不同动作/不同扩展名能否分流。

.DESCRIPTION
配合一个"假 WOPI 应用"（discovery 由中心 wwwroot 提供：http://192.0.2.3:5000/hosting/discovery）。
步骤：
  0) 打印现状（应为 0 条绑定）
  1) 绑 .dotx + view → 记录成功/失败
  2) 再绑一次同样的（.dotx + view）→ 验证"已存在则失败"（排他性）
  3) 绑 .dotx + edit（同扩展名、不同动作）→ 验证动作级分流是否可行
  4) 绑 .ppsx + view（不同扩展名）→ 验证扩展名级分流是否可行
  5) 打印 Get-SPWOPIBinding
  6) 清理：移除本脚本创建的全部绑定，并打印结果（保证现场还原）

注意：全程只动 .dotx/.ppsx 这类冷门扩展名，不影响 docx/xlsx/pptx 的正常打开行为。
#>
[CmdletBinding()]
param(
    [string]$WopiServer = '192.0.2.3',
    # 第二个名字指向同一个 discovery（用于验证"同一扩展名+动作能否绑两个不同应用"）
    [string]$WopiServer2 = '127.0.0.1',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\wopi-coexist.log'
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
        W ("   成功。输出：" + $text.Substring(0, [Math]::Min(160, $text.Length)))
        return $true
    } catch {
        W ("   失败：" + $_.Exception.Message)
        return $false
    }
}
try {
    try { Add-PSSnapin Microsoft.SharePoint.PowerShell -ErrorAction Stop } catch { W ('snapin: ' + $_.Exception.Message) }
    W ("0) 现状：绑定 " + @(Get-SPWOPIBinding).Count + " 条；区=" + (Get-SPWOPIZone))

    TryBind "1) 绑 .dotx + view → $WopiServer（把我们的服务登记成 WOPI 查看器）" { New-SPWOPIBinding -ServerName $WopiServer -AllowHTTP -Action view -Extension '.dotx' -Confirm:$false } | Out-Null
    TryBind "2) 同一 server 再绑一次 .dotx + view（预期失败：已存在）" { New-SPWOPIBinding -ServerName $WopiServer -AllowHTTP -Action view -Extension '.dotx' -Confirm:$false } | Out-Null
    TryBind "2b) 换一个 server($WopiServer2) 绑同样的 .dotx + view（验证跨应用是否互斥）" { New-SPWOPIBinding -ServerName $WopiServer2 -AllowHTTP -Action view -Extension '.dotx' -Confirm:$false } | Out-Null
    TryBind "3) 同扩展名不同动作：.dotx + edit（我们只声明 view）" { New-SPWOPIBinding -ServerName $WopiServer -AllowHTTP -Action edit -Extension '.dotx' -Confirm:$false } | Out-Null
    TryBind "4) 不同扩展名：.ppsx + view" { New-SPWOPIBinding -ServerName $WopiServer -AllowHTTP -Action view -Extension '.ppsx' -Confirm:$false } | Out-Null

    W '5) 当前绑定清单：'
    foreach ($b in @(Get-SPWOPIBinding)) {
        W ("   Action=" + $b.Action + " | Extension=" + $b.Extension + " | ProgId=" + $b.ProgId + " | Server=" + $b.ServerName)
    }

    W '6) 清理（还原现场）'
    # 参数名是 -Server（不是 -ServerName）：Remove-SPWOPIBinding 的过滤器写法见官方文档
    foreach ($srv in @($WopiServer, $WopiServer2)) {
        try { Remove-SPWOPIBinding -Server $srv -Confirm:$false -ErrorAction Continue | Out-Null } catch { W ("   Remove " + $srv + " 失败：" + $_.Exception.Message) }
    }
    # 兜底：万一还有残留（本脚本只绑冷门扩展名，清掉不会影响正常办公文档）
    foreach ($ext in @('.dotx', '.ppsx')) {
        foreach ($act in @('view', 'edit')) {
            try { Remove-SPWOPIBinding -Extension $ext -Action $act -Confirm:$false -ErrorAction SilentlyContinue | Out-Null } catch { }
        }
    }
    W ("   清理后绑定数 = " + @(Get-SPWOPIBinding).Count)
} catch { W ('未捕获异常: ' + $_.Exception.Message) }
W 'wopi-coexist-done'
