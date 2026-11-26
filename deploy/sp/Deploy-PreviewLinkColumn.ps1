<#
.SYNOPSIS
在文档库上加一个"归档预览"**超链接列**，并回填每行的预览入口（用户显式选择用我们的预览）。

.DESCRIPTION
- 超链接字段是原生字段类型：经典库与现代库都会渲染成可点链接（不像列格式化 JSON 只对现代生效，
  也不像 ScriptLink 在现代页面根本不加载 —— 见 docs/prd-archive-agent/SP2019现代页面-对接结论与可选方案.md）。
- 链接指向 `<文件URL>?spspreview=1`：由 WFE 模块接管 ——
    已归档 → 归档存储里的只读快照；未归档 → 以当前用户身份从 SP 读实时内容。
  点"文件名"仍走 SharePoint 原生行为（Office Online / 本机 Office），两种预览并存、由用户选择。

用法（在 SharePoint 服务器上）：
  -Action add     添加字段 + 加入默认视图 + 回填
  -Action backfill 只回填
  -Action show    查看字段与若干行取值
  -Action remove  从视图移除并回填为空（字段保留，避免破坏已有数据）
#>
[CmdletBinding()]
param(
    [ValidateSet('add', 'backfill', 'show', 'remove')][string]$Action = 'add',
    [string]$SiteUrl = 'http://win-0hcos5to4j1/sites/ArchTest01',
    [string]$LibraryUrl = '/Shared Documents',
    [string]$FieldTitle = '归档预览',
    [string]$FieldInternal = 'SpsPreviewLink',
    [string]$Marker = 'spspreview',
    # 用户实际访问站点用的基地址（例如 http://192.0.2.3）。
    # 为什么需要它：URL 字段会把站内相对地址解析成"当前 Web 的 URL"，而那是 AAM 主机名（win-0hcos5to4j1），
    # 客户端不一定解析得到；这里显式给一个用户可达的基地址。留空则用 $web.Url。
    [string]$BrowseBase = '',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\preview-link-column.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}
try {
    try { Add-PSSnapin Microsoft.SharePoint.PowerShell -ErrorAction Stop } catch { W ('snapin: ' + $_.Exception.Message) }
    $site = New-Object Microsoft.SharePoint.SPSite($SiteUrl)
    try {
        $web = $site.OpenWeb()
        try {
            $list = $web.GetList($web.Url.TrimEnd('/') + $LibraryUrl)
            W ("库：" + $list.Title + " | " + $list.RootFolder.ServerRelativeUrl)

            if ($Action -in @('add')) {
                if (-not $list.Fields.ContainsField($FieldInternal)) {
                    [void]$list.Fields.Add($FieldInternal, [Microsoft.SharePoint.SPFieldType]::URL, $false)
                    W ("已新增字段：" + $FieldInternal)
                } else { W ("字段已存在：" + $FieldInternal) }
                # 注意：Add() 返回的对象上直接改 Title 会报"找不到属性"（实测），必须重新取一次字段再改
                $f = $list.Fields[$FieldInternal]
                $f.Title = $FieldTitle
                $f.Description = '只读预览：归档文件看快照，未归档文件看实时内容（点文件名仍走 Office Online）'
                $f.Update()
                W ("字段标题已设为：" + $FieldTitle)
                $view = $list.DefaultView
                if (-not $view.ViewFields.Contains($FieldInternal)) {
                    $view.ViewFields.Add($FieldInternal); $view.Update(); W '已加入默认视图'
                }
            }

            if ($Action -in @('add', 'backfill')) {
                $n = 0
                $failed = 0
                $failedSamples = @()
                foreach ($it in $list.Items) {
                    $fileRef = $null
                    try { $fileRef = [string]$it["FileRef"] } catch { }
                    if ([string]::IsNullOrWhiteSpace($fileRef)) { continue }      # 跳过文件夹
                    # 用**站内相对地址**：FileRef 本身已是 /sites/... 服务器相对路径。
                    # 之前用 $web.Url + FileRef 会拼成 /sites/ArchTest01/sites/ArchTest01/...（站点路径重复，实测踩过）。
                    # 相对地址还能规避"用户从 IP 访问 / AAM 主机名访问"不一致的问题。
                    $base = if ([string]::IsNullOrWhiteSpace($BrowseBase)) { $web.Url.TrimEnd('/') } else { $BrowseBase.TrimEnd('/') }
                    # 路径必须 URL 编码：SP2019 的 URL 字段会校验，带空格的地址会报"无效的 URL 值"（2016 上宽松，
                    # 2019 上实测直接失败）。EscapeUriString 保留 "/"，把空格与中文都编码掉。
                    $encPath = [uri]::EscapeUriString($fileRef)
                    $url = ($base + $encPath + '?' + $Marker + '=1')
                    # 逐行容错：某一行地址不合法不能把整轮回填打断（实测 2019 上就栽在某一行的 URL 校验上）
                    try {
                        $it[$FieldInternal] = "$url, 只读预览"
                        $it.Update()
                        $n++
                    } catch {
                        $failed++
                        if ($failedSamples.Count -lt 5) { $failedSamples += ($fileRef + " | " + $_.Exception.Message.Replace("`r", ' ').Replace("`n", ' ')) }
                    }
                }
                W ("已回填 " + $n + " 行，失败 " + $failed + " 行")
                foreach ($s in $failedSamples) { W ("  失败样本：" + $s.Substring(0, [Math]::Min(160, $s.Length))) }
            }
            if ($Action -eq 'remove') {
                foreach ($it in $list.Items) {
                    try { $it[$FieldInternal] = $null; $it.Update() } catch { }
                }
                $view = $list.DefaultView
                if ($view.ViewFields.Contains($FieldInternal)) { $view.ViewFields.Delete($FieldInternal); $view.Update() }
                W '已清空取值并从视图移除（字段保留）'
            }

            W '--- 抽样 ---'
            $c = 0
            foreach ($it in $list.Items) {
                try { $v = [string]$it[$FieldInternal] } catch { $v = '' }
                if ([string]::IsNullOrWhiteSpace($v)) { continue }
                $v = $it[$FieldInternal]
                W ("   " + $it["FileLeafRef"] + " -> " + $v)
                if (++$c -ge 6) { break }
            }
        } finally { $web.Dispose() }
    } finally { $site.Dispose() }
} catch { W ('异常: ' + $_.Exception.Message) }
W 'preview-link-column-done'
