# Deploy / rollback the Archive.OnlineOpen HttpModule on a SharePoint web application (runs ON the server).
# ASCII-only (Windows PowerShell 5.1 safe). See tools/Run-OnSharePoint.ps1 for the transport.
param(
    [Parameter(Mandatory = $true)][ValidateSet('deploy', 'rollback', 'status')][string]$Action,
    [string]$WebAppPath = 'C:\inetpub\wwwroot\wss\VirtualDirectories\80',
    [string]$StageDir = 'C:\SharePointMonitoring\OnlineOpenStage',
    [string]$CenterBaseUrl = 'http://192.0.2.3:5000',
    [string]$SitePaths = '/sites/ArchTest01',
    # 站点对象模型用的 AAM 主机（现场：站点用 IP 访问，但 AAM 里登记的是主机名）
    [string]$SomHost = 'http://win-0hcos5to4j1',
    # 中心不可达时：false = 写动词 403、读放行（安全优先，默认）；true = 全部放行（旧行为，不推荐）
    # 用字符串接收：经 `powershell -File` 调用时 bool 型参数只接受 $True/$False 字面量，
    # 传 `-FailOpen:$false` 会被当成字符串 "System.String" 转换失败（现场实测：脚本秒退 exit=1）。
    [string]$FailOpen = 'false',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\onlineopen-deploy.log'
)

$ErrorActionPreference = 'Continue'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}

$webConfig = Join-Path $WebAppPath 'web.config'
$binDir = Join-Path $WebAppPath 'bin'
$marker = Join-Path $WebAppPath 'web.config.archiveopen.bak'

if ($Action -eq 'status') {
    W ("web.config exists: " + (Test-Path $webConfig))
    W ("backup exists: " + (Test-Path $marker))
    if (Test-Path $webConfig) {
        $xml = New-Object System.Xml.XmlDocument
        $xml.Load($webConfig)
        $node = $xml.SelectSingleNode("//modules/add[@name='ArchiveOnlineOpen']")
        W ("module registered: " + ($null -ne $node))
    }
    if (Test-Path $binDir) {
        W ("bin has Archive.OnlineOpen.dll: " + (Test-Path (Join-Path $binDir 'Archive.OnlineOpen.dll')))
    }
    W 'done'
    exit 0
}

if ($Action -eq 'deploy') {
    if (-not (Test-Path $stageDir)) { W "FATAL: stage dir not found: $StageDir"; exit 2 }
    if (-not (Test-Path $marker)) { Copy-Item -LiteralPath $webConfig -Destination $marker -Force; W "backed up web.config -> $marker" }
    else { W "backup already exists: $marker" }

    # 1) copy module assemblies into the web app bin
    if (-not (Test-Path $binDir)) { New-Item -ItemType Directory -Force -Path $binDir | Out-Null }
    $copied = 0
    foreach ($dll in Get-ChildItem -LiteralPath $stageDir -Filter '*.dll' -File) {
        Copy-Item -LiteralPath $dll.FullName -Destination (Join-Path $binDir $dll.Name) -Force
        $copied++
    }
    W "copied $copied assemblies to $binDir"

    # 2) patch web.config (appSettings + module registration)
    $xml = New-Object System.Xml.XmlDocument
    $xml.PreserveWhitespace = $true
    $xml.Load($webConfig)

    $appSettings = $xml.SelectSingleNode('/configuration/appSettings')
    if ($null -eq $appSettings) {
        $appSettings = $xml.CreateElement('appSettings')
        [void]$xml.DocumentElement.AppendChild($appSettings)
        W 'created <appSettings> section'
    }
    $pairs = @{
        'ArchiveOnlineOpen:CenterBaseUrl' = $CenterBaseUrl
        'ArchiveOnlineOpen:SitePaths'     = $SitePaths
        'ArchiveOnlineOpen:FailOpen'      = $(if ($FailOpen -match '^(true|1|yes)$') { 'true' } else { 'false' })
        'ArchiveOnlineOpen:CacheSeconds'  = '30'
        'ArchiveOnlineOpen:TimeoutSeconds' = '5'
        'ArchiveOnlineOpen:WopiViewerUrlSrc' = 'http://192.0.2.3:8080/?WOPISrc='
        # 未归档文件走我们的预览：预览服务地址/调用方 Key/中转目录/取件口令
        'ArchiveOnlineOpen:DocPreviewBaseUrl' = 'http://192.0.2.3:8080'
        'ArchiveOnlineOpen:DocPreviewApiKey'  = 'REPLACE_WITH_SECRET'
        'ArchiveOnlineOpen:StageDir'          = 'C:\ProgramData\ArchiveOnlineOpen\stage'
        'ArchiveOnlineOpen:StageTtlSeconds'   = '900'
        'ArchiveOnlineOpen:StageSweepSeconds' = '300'
        'ArchiveOnlineOpen:StageMaxMb'        = '2048'
        'ArchiveOnlineOpen:StageKey'          = 'sps-stage-key-2026'
        'ArchiveOnlineOpen:PreviewMarker'     = 'spspreview'
        'ArchiveOnlineOpen:SomHost'           = $SomHost
    }
    foreach ($k in $pairs.Keys) {
        $node = $appSettings.SelectSingleNode("add[@key='$k']")
        if ($null -eq $node) {
            $node = $xml.CreateElement('add')
            $node.SetAttribute('key', $k)
            [void]$appSettings.AppendChild($node)
            W "appSettings += $k"
        }
        $node.SetAttribute('value', $pairs[$k])
    }

    $modules = $xml.SelectSingleNode('/configuration/system.webServer/modules')
    if ($null -eq $modules) {
        $sws = $xml.SelectSingleNode('/configuration/system.webServer')
        if ($null -eq $sws) { $sws = $xml.CreateElement('system.webServer'); [void]$xml.DocumentElement.AppendChild($sws) }
        $modules = $xml.CreateElement('modules')
        [void]$sws.AppendChild($modules)
        W 'created <system.webServer><modules>'
    }
    if ($null -eq $modules.SelectSingleNode("add[@name='ArchiveOnlineOpen']")) {
        $add = $xml.CreateElement('add')
        $add.SetAttribute('name', 'ArchiveOnlineOpen')
        $add.SetAttribute('type', 'Archive.OnlineOpen.ArchiveOnlineOpenModule, Archive.OnlineOpen')
        # 不能加 preCondition="managedHandler"：SharePoint 的文档下载走非托管处理器，
        # 带该前提的模块不会被调用（实测：PUT 直接落盘、GET 未拦截）。
        # 必须注册在**最前**：排在 SharePoint 自己的模块（SPRequestModule 等）之后时，
        # 请求在到达本模块的 BeginRequest 前已被 SP 管道处理完（实测 PUT 200、OPTIONS 为 SP 应答）。
        $anchor = $null
        foreach ($child in $modules.ChildNodes) {
            if ($child.NodeType -eq 'Element' -and $child.Name -ne 'clear') { $anchor = $child; break }
        }
        if ($null -ne $anchor) { [void]$modules.InsertBefore($add, $anchor) } else { [void]$modules.AppendChild($add) }
        W 'module registered FIRST: ArchiveOnlineOpen'
    } else { W 'module already registered' }

    # 3) assembly binding redirects —— SharePoint/其他产品已加载不同版本的 System.* 依赖，
    #    不加重定向会在运行时抛"程序集清单定义与程序集引用不匹配"（实测：解析调用失败 → 静默放行）。
    $redirects = @(
        @{ n = 'System.Runtime.CompilerServices.Unsafe'; v = '6.0.0.0'; t = 'b03f5f7f11d50a3a' },
        @{ n = 'System.Text.Json'; v = '8.0.0.5'; t = 'cc7b13ffcd2ddd51' },
        @{ n = 'System.Text.Encodings.Web'; v = '8.0.0.0'; t = 'cc7b13ffcd2ddd51' },
        @{ n = 'System.Memory'; v = '4.0.1.2'; t = 'cc7b13ffcd2ddd51' },
        @{ n = 'System.Buffers'; v = '4.0.3.0'; t = 'cc7b13ffcd2ddd51' },
        @{ n = 'System.Numerics.Vectors'; v = '4.1.4.0'; t = 'b03f5f7f11d50a3a' },
        @{ n = 'System.Threading.Tasks.Extensions'; v = '4.2.0.1'; t = 'cc7b13ffcd2ddd51' },
        @{ n = 'System.ValueTuple'; v = '4.0.3.0'; t = 'cc7b13ffcd2ddd51' },
        @{ n = 'Microsoft.Bcl.AsyncInterfaces'; v = '8.0.0.0'; t = 'cc7b13ffcd2ddd51' }
    )
    $runtime = $xml.SelectSingleNode('/configuration/*[local-name()="runtime"]')
    if ($null -eq $runtime) {
        $runtime = $xml.CreateElement('runtime')
        [void]$xml.DocumentElement.AppendChild($runtime)
        W 'created <runtime> section'
    }
    $binding = $runtime.SelectSingleNode('*[local-name()="assemblyBinding"]')
    if ($null -eq $binding) {
        $binding = $xml.CreateElement('assemblyBinding')
        $binding.SetAttribute('xmlns', 'urn:schemas-microsoft-com:asm.v1')
        [void]$runtime.AppendChild($binding)
        W 'created <assemblyBinding>'
    }
    $ensured = 0
    foreach ($r in $redirects) {
        $nodes = $binding.SelectNodes("*[local-name()='dependentAssembly'][*[local-name()='assemblyIdentity'][@name='$($r.n)']]")
        if ($nodes.Count -gt 0) { foreach ($n in $nodes) { [void]$binding.RemoveChild($n) } }
        # 必须在 asm.v1 命名空间下创建：父 <assemblyBinding> 带 xmlns 时，无命名空间的子元素会被 CLR 忽略
        $asmNs = 'urn:schemas-microsoft-com:asm.v1'
        $da = $xml.CreateElement('dependentAssembly', $asmNs)
        $id = $xml.CreateElement('assemblyIdentity', $asmNs)
        $id.SetAttribute('name', $r.n); $id.SetAttribute('publicKeyToken', $r.t); $id.SetAttribute('culture', 'neutral')
        $rb = $xml.CreateElement('bindingRedirect', $asmNs)
        $rb.SetAttribute('oldVersion', '0.0.0.0-99.0.0.0'); $rb.SetAttribute('newVersion', $r.v)
        [void]$da.AppendChild($id); [void]$da.AppendChild($rb)
        [void]$binding.AppendChild($da)
        $ensured++
    }
    W "binding redirects ensured: $ensured"

    $xml.Save($webConfig)
    W 'web.config saved'

    # 2.5) 模块自检日志目录：PostAuthenticateRequest 阶段线程可能是"被模拟的登录用户"，
    # 目录/文件 ACL 太紧会导致 Diag 写不进去、排查时看不到任何线索（现场实测）。
    $diagDir = Join-Path $env:ProgramData 'ArchiveOnlineOpen'
    if (-not (Test-Path -LiteralPath $diagDir)) { New-Item -ItemType Directory -Path $diagDir -Force | Out-Null }
    & icacls $diagDir /grant '*S-1-5-32-545:(OI)(CI)M' /T /C 2>&1 | Out-Null
    W ("diag dir writable grant applied: {0} (Users:Modify)" -f $diagDir)

    # 3) recycle the application pool of this IIS site
    try {
        Import-Module WebAdministration -ErrorAction Stop
        $site = Get-Website | Where-Object { $_.physicalPath -eq $WebAppPath } | Select-Object -First 1
        if ($site) {
            W ("iis site=" + $site.Name + " appPool=" + $site.applicationPool)
            Restart-WebAppPool -Name $site.applicationPool -ErrorAction Stop
            W ("recycled app pool: " + $site.applicationPool)
        } else { W "WARN: iis site not found for $WebAppPath"; iisreset /noforce }
    } catch { W ("app pool recycle failed, falling back to iisreset: " + $_.Exception.Message); iisreset /noforce }
    W 'done'
    exit 0
}

if ($Action -eq 'rollback') {
    if (-not (Test-Path $marker)) { W "FATAL: backup not found: $marker"; exit 2 }
    Copy-Item -LiteralPath $marker -Destination $webConfig -Force
    W 'web.config restored from backup'
    foreach ($name in @('Archive.OnlineOpen.dll', 'Archive.Core.dll', 'System.Text.Json.dll', 'System.Text.Encodings.Web.dll', 'System.Memory.dll', 'System.Buffers.dll', 'System.Numerics.Vectors.dll', 'System.Runtime.CompilerServices.Unsafe.dll', 'System.Threading.Tasks.Extensions.dll', 'System.ValueTuple.dll', 'Microsoft.Bcl.AsyncInterfaces.dll')) {
        $p = Join-Path $binDir $name
        if (Test-Path $p) { Remove-Item -LiteralPath $p -Force; W "removed $name" }
    }
    try {
        Import-Module WebAdministration -ErrorAction Stop
        $site = Get-Website | Where-Object { $_.physicalPath -eq $WebAppPath } | Select-Object -First 1
        if ($site) { Restart-WebAppPool -Name $site.applicationPool; W ("recycled app pool: " + $site.applicationPool) }
    } catch { iisreset /noforce }
    W 'done'
    exit 0
}
