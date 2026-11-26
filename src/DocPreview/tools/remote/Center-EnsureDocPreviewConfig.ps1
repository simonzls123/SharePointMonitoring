<#
.SYNOPSIS
在目标机的归档中心 appsettings.json 里确保存在 DocPreview 对接段（不动其它配置）。
#>
[CmdletBinding()]
param(
    [string]$ApiDir = 'C:\SharePointMonitoring\Api',
    [string]$BaseUrl = 'http://192.0.2.3:8080',
    [string]$ApiKey = 'REPLACE_WITH_SECRET',
    [string]$PublicBaseUrl = 'http://192.0.2.3:5000',
    [string]$LogFile = 'C:\SharePointMonitoring\tools\center-docpreview-config.log'
)

$lines = New-Object System.Collections.Generic.List[string]
function Say([string]$text) { $lines.Add($text) | Out-Null; Write-Host $text }

try {
    $path = Join-Path $ApiDir 'appsettings.json'
    if (-not (Test-Path $path)) { throw "找不到 $path" }
    Say "== 写入 DocPreview 对接配置 → $path =="

    $json = Get-Content $path -Raw -Encoding UTF8 | ConvertFrom-Json
    $section = [pscustomobject]@{
        Enabled           = $true
        BaseUrl           = $BaseUrl
        ApiKey            = $ApiKey
        PublicBaseUrl     = $PublicBaseUrl
        EditEnabled       = $true
        SessionTtlSeconds = 1800
        MaxWriteBackBytes = 314572800
    }
    if ($json.PSObject.Properties.Name -contains 'DocPreview') {
        $json.DocPreview = $section
        Say '已更新现有 DocPreview 段'
    } else {
        $json | Add-Member -NotePropertyName 'DocPreview' -NotePropertyValue $section
        Say '已新增 DocPreview 段'
    }
    ($json | ConvertTo-Json -Depth 12) | Set-Content -LiteralPath $path -Encoding UTF8
    Say (($json.DocPreview | ConvertTo-Json -Compress))

    Say '-- 重启中心服务 --'
    Say ((& sc.exe stop SharePointMonitoring.Api 2>&1 | Out-String).Trim())
    Start-Sleep -Seconds 4
    Say ((& sc.exe start SharePointMonitoring.Api 2>&1 | Out-String).Trim())
    Start-Sleep -Seconds 6

    foreach ($i in 1..15) {
        try {
            $h = Invoke-RestMethod 'http://127.0.0.1:5000/health' -TimeoutSec 6
            Say ("health=" + $h.status)
            break
        } catch { Start-Sleep -Seconds 3 }
    }
    try {
        $probe = Invoke-RestMethod 'http://127.0.0.1:5000/api/archive/diag/docpreview' -TimeoutSec 10 -ErrorAction Stop
        Say ("docpreview 自检：" + ($probe | ConvertTo-Json -Compress))
    } catch { Say ("（暂无 /api/archive/diag/docpreview 自检端点，跳过）") }
} catch {
    Say ("!! 失败：" + $_.Exception.Message)
} finally {
    Say 'done'
    $lines | Set-Content -LiteralPath $LogFile -Encoding UTF8
}
