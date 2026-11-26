<# 把 500 响应的正文抓出来（IIS 的 500.19 页面里会写明 配置错误/节名/配置文件）。 #>
[CmdletBinding()]
param(
    [string]$Url = 'http://localhost/docpreview/health',
    [string]$LogFile = 'C:\SharePointMonitoring\tools\docpreview-500body.log'
)

$lines = New-Object System.Collections.Generic.List[string]
function Say([string]$text) { $lines.Add($text) | Out-Null; Write-Host $text }

try {
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    $req = [System.Net.HttpWebRequest]::Create($Url)
    $req.Method = 'GET'
    $req.AllowAutoRedirect = $false
    $req.Timeout = 60000
    try {
        $resp = $req.GetResponse()
        $reader = New-Object IO.StreamReader($resp.GetResponseStream())
        Say ("HTTP " + [int]$resp.StatusCode)
        Say $reader.ReadToEnd()
    } catch [System.Net.WebException] {
        $r = $_.Exception.Response
        if ($r) {
            Say ("HTTP " + [int]$r.StatusCode + "  " + $r.StatusDescription)
            Say ("Server: " + $r.Headers['Server'])
            Say ("--- 响应正文 ---")
            $reader = New-Object IO.StreamReader($r.GetResponseStream())
            $body = $reader.ReadToEnd()
            # 去掉 HTML 标签，只留文字
            $text = [regex]::Replace($body, '<[^>]+>', ' ')
            $text = [regex]::Replace($text, '&nbsp;', ' ')
            $text = [regex]::Replace($text, '\s{2,}', "`n")
            Say $text.Trim()
        } else {
            Say ("ERR " + $_.Exception.Message)
        }
    }
} catch {
    Say ("!! " + $_.Exception.Message)
} finally {
    Say 'done'
    $lines | Set-Content -LiteralPath $LogFile -Encoding UTF8
}
