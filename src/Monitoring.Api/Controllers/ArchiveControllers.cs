using Archive.Core.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Monitoring.Api.Contracts;
using Monitoring.Api.Services;

namespace Monitoring.Api.Controllers;

/// <summary>归档策略（设计文档 29.14）。</summary>
[ApiController]
[Route("api/archive/policies")]
public sealed class ArchivePolicyController : ApiControllerBase
{
    private readonly ArchiveService _svc;
    public ArchivePolicyController(ArchiveService svc) => _svc = svc;

    [HttpGet]
    public async Task<IActionResult> List() => Ok(await _svc.GetPoliciesAsync());

    [HttpPost]
    public async Task<IActionResult> Create([FromBody] PolicyRequest req)
    {
        if (!IsSystemAdmin) return ForbiddenResult();
        var p = await _svc.CreatePolicyAsync(req, Actor);
        return Ok(p);
    }

    [HttpPut("{id:long}")]
    public async Task<IActionResult> Update(long id, [FromBody] PolicyRequest req)
    {
        if (!IsSystemAdmin) return ForbiddenResult();
        return await _svc.UpdatePolicyAsync(id, req, Actor) ? Ok() : NotFound();
    }

    [HttpPost("{id:long}/scan")]
    public async Task<IActionResult> Scan(long id)
    {
        // PRD v3 A22：停用策略不参与扫描（Agent 侧下发与定时扫描也已按 enabled 过滤）
        var enabled = await _svc.IsPolicyEnabledAsync(id);
        if (enabled == null) return NotFound();
        if (enabled == false) return Conflict(new { kind = "PolicyDisabled", message = "策略已停用，扫描已跳过（如需扫描请先启用策略）" });
        var result = await _svc.ScanPolicyAsync(id, Actor);
        return result == null ? NotFound() : Ok(result);
    }

    /// <summary>PRD v3 R1：保存/执行前预估命中（含访问热度条件复算与数据可信度）。</summary>
    [HttpGet("{id:long}/dry-run")]
    public async Task<IActionResult> DryRun(long id)
    {
        var result = await _svc.DryRunPolicyAsync(id);
        return result == null ? NotFound() : Ok(result);
    }

    /// <summary>PRD v3 R1：可选文件夹清单（来自最近扫描结果，供策略文件夹选择器）。</summary>
    [HttpGet("folders")]
    public async Task<IActionResult> Folders([FromQuery] string? siteUrl)
        => Ok(await _svc.GetPolicyFoldersAsync(siteUrl));

}

/// <summary>归档项、候选、任务、还原（设计文档 29.14）。</summary>
[ApiController]
[Route("api/archive")]
public sealed class ArchiveItemController : ApiControllerBase
{
    private readonly ArchiveService _svc;
    private readonly ArchiveSettingsService _settings;
    private readonly IConfiguration _cfg;
    public ArchiveItemController(ArchiveService svc, ArchiveSettingsService settings, IConfiguration cfg)
    { _svc = svc; _settings = settings; _cfg = cfg; }

    [HttpGet("storage-info")]
    public async Task<IActionResult> StorageInfo() => Ok(await _settings.GetStorageInfoAsync());

    /// <summary>PRD v3 R3：访问采集组件健康度（水位 + 可信起点 + 最后成功时间）。</summary>
    [HttpGet("access/collector-health")]
    public async Task<IActionResult> AccessCollectorHealth() => Ok(await _svc.GetAccessCollectorHealthAsync());

    /// <summary>PRD v3 R3：单文档访问热度（前端展示"多久没被访问/访问过几次"与数据可信度）。</summary>
    [HttpGet("access/summary")]
    public async Task<IActionResult> DocumentAccess([FromQuery] string archiveId)
    {
        var r = await _svc.GetDocumentAccessAsync(archiveId);
        return r == null ? NotFound() : Ok(r);
    }

    /// <summary>存储设置（可编辑安全子集）：当前有效值 + 是否被 DB 覆盖 + 加密只读状态。仅 SystemAdmin。</summary>
    [HttpGet("storage-settings")]
    public async Task<IActionResult> StorageSettings()
    {
        if (!IsSystemAdmin) return ForbiddenResult();
        return Ok(await _settings.GetForEditAsync());
    }

    /// <summary>更新存储设置（仅 SystemAdmin；加密密钥不在此处）。后端/根目录改动需重启 API 生效。</summary>
    [HttpPut("storage-settings")]
    public async Task<IActionResult> UpdateStorageSettings([FromBody] ArchiveSettingsRequest req)
    {
        if (!IsSystemAdmin) return ForbiddenResult();
        if (string.Equals(req.Backend, "AzureBlob", StringComparison.OrdinalIgnoreCase)
            && string.IsNullOrWhiteSpace(_cfg["Archive:AzureBlob:ConnectionString"]))
            return BadRequest(new { message = "切换 Azure Blob 后端前，请先在服务器配置 Archive:AzureBlob:ConnectionString（连接串为机密，不在页面管理）。" });
        var restartRequired = await _settings.UpdateAsync(req, Actor);
        return Ok(new { restartRequired });
    }

    /// <summary>立即执行一轮自动归档（对「自动归档」策略的已审批项执行归档+删源）。仅 SystemAdmin；后台也会按间隔自动执行。</summary>
    [HttpPost("auto-run")]
    public async Task<IActionResult> AutoRun([FromServices] AutoArchiveService auto)
    {
        if (!IsSystemAdmin) return ForbiddenResult();
        var cap = int.TryParse(_cfg["Archive:AutoArchiveMaxFilesPerRun"], out var c) && c > 0 ? c : 50;
        return Ok(await auto.RunOnceAsync(cap, Actor));
    }

    /// <summary>PRD V1.1 R6：归档 Agent 任务监控聚合——每 Agent（ARCHIVE 角色）心跳 + worker 明细（含 Stale 判定）
    /// + 按网站集任务摘要 + 扫描状态（archive_scan_state），供前端 5s 轮询。</summary>
    /// <param name="staleMinutes">"在线"判定阈值（分钟，默认 5）：前端用它做 全部/在线/离线 过滤。</param>
    [HttpGet("agents/monitor")]
    public async Task<IActionResult> AgentMonitor([FromQuery] int? staleMinutes) => Ok(await _svc.GetAgentMonitorAsync(staleMinutes));

    /// <summary>清理离线 Agent 登记行（ServerNodes/槽位/网站集绑定）；仍持有 Running 租约的一律保留。</summary>
    [HttpPost("agents/prune")]
    public async Task<IActionResult> PruneAgents([FromBody] AgentPruneRequest req)
    {
        if (!IsSystemAdmin) return ForbiddenResult();
        var minutes = req?.OlderThanMinutes ?? 60;
        return Ok(await _svc.PruneAgentsAsync(minutes, Actor));
    }

    [HttpGet("candidates")]
    public async Task<IActionResult> Candidates() => Ok(await _svc.GetItemsAsync("Candidate"));

    [HttpGet("items")]
    public async Task<IActionResult> Items([FromQuery] string? status, [FromQuery] string? keyword)
        => Ok(await _svc.GetItemsAsync(status, keyword));

    [HttpGet("items/{archiveId}")]
    public async Task<IActionResult> Item(string archiveId)
    {
        var item = await _svc.GetItemAsync(archiveId);
        return item == null ? NotFound() : Ok(item);
    }

    /// <summary>
    /// 归档内容直读入口，供占位 .url 的 Office 协议链接使用。
    /// 示例：ms-word:ofe%7Cu%7Chttps://monitor/api/archive/open/{archiveId}/file.docx
    /// </summary>
    [HttpGet("open/{archiveId}/{fileName?}")]
    [HttpHead("open/{archiveId}/{fileName?}")]
    public async Task<IActionResult> OpenArchivedContent(string archiveId, string? fileName, [FromServices] IArchiveStorage storage,
        [FromServices] ArchiveDocPreviewClient docPreview = null!, [FromServices] ArchivePreviewService preview = null!,
        [FromQuery] int raw = 0, [FromQuery] string? mode = null)
    {
        var httpMethod = Request.Method;
        var item = await _svc.GetItemAsync(archiveId);
        if (item == null)
        {
            await _svc.WriteOpenAuditAsync(archiveId, Actor, httpMethod, "NotFound", ClientIp, ClientUserAgent);
            return NotFound();
        }
        if (string.IsNullOrWhiteSpace(item.Sha256))
        {
            await _svc.WriteOpenAuditAsync(archiveId, Actor, httpMethod, "Error", ClientIp, ClientUserAgent);
            return BadRequest(new { message = "归档内容尚未完成校验，不能打开" });
        }
        if (string.Equals(Actor, "anonymous", StringComparison.OrdinalIgnoreCase))
        {
            await _svc.WriteOpenAuditAsync(archiveId, Actor, httpMethod, "DeniedAnonymous", ClientIp, ClientUserAgent);
            return IdentityRequired();
        }
        if (!await _svc.UserCanReadArchiveAsync(item, Actor))
        {
            await _svc.WriteOpenAuditAsync(archiveId, Actor, httpMethod, "DeniedNoPermission", ClientIp, ClientUserAgent);
            return StatusCode(403, new { message = "用户无原文档库访问权限" });
        }

        // ===================== SP 端"点开就是在线预览"（PRD v3.1 打通）=====================
        // SharePoint 里的归档占位/快捷方式最终都跳到这个 URL。这里按**请求类型分流**：
        //   · 浏览器导航（Accept: text/html 且不是 Office/WebDAV 客户端）→ 返回在线打开页，内嵌 DocPreview 查看器/编辑器；
        //   · Office 桌面端 / WebDAV / ?raw=1 → 照旧吐原始字节（保证"用 Word 打开"和 WebDAV 挂载不受影响）。
        // 这样**不需要重新归档**，现网已有的占位立刻就能用上 DocPreview。
        if (raw == 0 && docPreview.Enabled && WantsBrowserPage(Request))
        {
            var openName = string.IsNullOrWhiteSpace(item.FileName) ? (fileName ?? archiveId) : item.FileName!;
            var ticket = preview.IssueTicket(archiveId, openName, Actor, TimeSpan.FromSeconds(docPreview.Options.SessionTtlSeconds));
            var baseUrl = docPreview.Options.PublicBaseUrl.TrimEnd('/');
            var readUrl = $"{baseUrl}/api/archive/preview/content/{Uri.EscapeDataString(archiveId)}/{Uri.EscapeDataString(openName)}?t={Uri.EscapeDataString(ticket)}";
            var wantEdit = string.Equals(mode, "edit", StringComparison.OrdinalIgnoreCase) && docPreview.Options.EditEnabled;
            var writeUrl = wantEdit
                ? $"{baseUrl}/api/archive/preview/writeback/{Uri.EscapeDataString(archiveId)}?t={Uri.EscapeDataString(ticket)}"
                : null;
            var session = await docPreview.CreateSessionAsync(openName, readUrl, writeUrl, Actor, wantEdit ? "edit" : "view", HttpContext.RequestAborted);
            await _svc.WriteOpenAuditAsync(archiveId, Actor, httpMethod, wantEdit ? "DocPreviewOpenEdit" : "DocPreviewOpen", ClientIp, ClientUserAgent);
            return Content(BuildBrowserOpenPage(archiveId, openName, item, session, docPreview.Options.EditEnabled, wantEdit),
                "text/html; charset=utf-8");
        }

        Stream stream;
        try
        {
            stream = await storage.OpenReadAsync(archiveId);
        }
        catch (FileNotFoundException)
        {
            await _svc.WriteOpenAuditAsync(archiveId, Actor, httpMethod, "NotFound", ClientIp, ClientUserAgent);
            return NotFound(new { message = "归档文件不存在" });
        }
        catch (DirectoryNotFoundException)
        {
            await _svc.WriteOpenAuditAsync(archiveId, Actor, httpMethod, "NotFound", ClientIp, ClientUserAgent);
            return NotFound(new { message = "归档存储目录不存在" });
        }

        var name = string.IsNullOrWhiteSpace(item.FileName) ? (fileName ?? archiveId) : item.FileName!;
        // PRD v3 R8：只读在线打开——inline（浏览器/Office 内联打开，不强制下载）+ 只读标记 + Range 支持
        await _svc.WriteOpenAuditAsync(archiveId, Actor, httpMethod, "Allowed", ClientIp, ClientUserAgent);
        Response.Headers["Content-Disposition"] = "inline; filename*=UTF-8''" + Uri.EscapeDataString(name);
        Response.Headers["X-Archive-ReadOnly"] = "1";
        Response.Headers["Accept-Ranges"] = "bytes";
        return File(stream, ContentTypeFor(name), enableRangeProcessing: true);
    }

    /// <summary>PRD v3 R8：WFE 只读代理模块按 URL 解析"该路径是否已归档"。</summary>
    [HttpGet("online-open/resolve")]
    public async Task<IActionResult> ResolveOnlineOpen([FromQuery] string? siteUrl, [FromQuery] string? url)
        => Ok(await _svc.ResolveOnlineOpenAsync(siteUrl, url));

    /// <summary>PRD v3 R8 降级链：按需水合（打开归档文档时先还原回文档库，再正常打开）。</summary>
    [HttpPost("online-open/recall")]
    public async Task<IActionResult> OnlineOpenRecall([FromBody] RecallRequest req)
    {
        if (string.Equals(Actor, "anonymous", StringComparison.OrdinalIgnoreCase))
        {
            await _svc.WriteOpenAuditAsync(req.ArchiveId, Actor, "RECALL", "DeniedAnonymous", ClientIp, ClientUserAgent);
            return Unauthorized(new { message = "按需水合需要 Windows/AD 身份认证" });
        }
        var (kind, payload) = await _svc.RequestRecallAsync(req, Actor);
        return kind switch { "NotFound" => NotFound(), _ => Ok(payload) };
    }

    /// <summary>PRD v3 R8/A20：打开审计查询（谁在什么时候打开了哪个归档文档、谁试图写）。</summary>
    [HttpGet("open-audit")]
    public async Task<IActionResult> OpenAudits([FromQuery] string? archiveId, [FromQuery] int take = 100)
        => Ok(await _svc.GetOpenAuditsAsync(archiveId, take));

    /// <summary>PRD v3 R10-4 / A19 / A20：打开观测统计（窗口内成功/权限拒绝/匿名拒绝/写尝试/未知/错误 + Top 文档）。</summary>
    [HttpGet("open-audit/stats")]
    public async Task<IActionResult> OpenAuditStats([FromQuery] int windowHours = 24, [FromQuery] int top = 10)
        => Ok(await _svc.GetOpenAuditStatsAsync(windowHours, top));

    // —— 归档文件"自己的预览"（2026-09-20）：只读、快（大文件流式/缓存）、稳（可降级）——

    /// <summary>
    /// 预览信息：决定"怎么给用户看"（pdf/图片/文本/docx/xlsx/office-pdf/下载），并签发短时效票据 URL。
    /// 票据是必须的：浏览器里的 iframe/img 带不了自定义鉴权头。
    /// </summary>
    [HttpGet("preview/info/{archiveId}")]
    public async Task<IActionResult> PreviewInfo(string archiveId, [FromServices] ArchivePreviewService preview,
        [FromServices] ArchivePreviewConverter converter, [FromServices] IArchiveStorage storage,
        [FromServices] ArchiveDocPreviewClient docPreview = null!)
    {
        var item = await _svc.GetItemAsync(archiveId);
        if (item == null) return NotFound(new { message = "归档项不存在" });
        if (string.IsNullOrWhiteSpace(item.Sha256)) return BadRequest(new { message = "归档内容尚未完成校验" });
        var actor = Actor;
        if (string.Equals(actor, "anonymous", StringComparison.OrdinalIgnoreCase)) return IdentityRequired();
        if (!await _svc.UserCanReadArchiveAsync(item, actor))
            return StatusCode(403, new { message = "用户无原文档库访问权限" });

        var name = string.IsNullOrWhiteSpace(item.FileName) ? archiveId : item.FileName!;
        var (viewer, reason) = preview.ResolveViewer(name, item.FileLength);
        var repaired = false; string? repairNote = null;
        // "护栏判定的下载"（损坏且修复失败 / Excel 单元格超限 / 没有工作表）要**保留自己的原因**，
        // 不要再外送给独立预览服务去试（那边对同一份文件同样会失败，白等一轮转换）。
        var guardDownload = false;
        // 结构损坏判定（现场需求：区分"损坏文件、Word 打开要修复"与"格式不支持"）：
        // 浏览器引擎对损坏文件只会报同一句 page size 错误，看不出原因 → 这里先体检，直接把真实原因告诉用户。
        if (viewer is "docx" or "xlsx" or "pptx")
        {
            try
            {
                await using var probeStream = await storage.OpenReadAsync(archiveId);
                var (damaged, damageReason) = ArchivePreviewService.ProbeOoxmlDamage(probeStream, name);
                if (damaged)
                {
                    // 先尝试"检测到损坏就修复"（纯 .NET 抢救，无需 Office/LibreOffice）
                    var rep = ArchivePreviewRepair.TryRepairCached(item.Sha256!, name,
                        () => storage.OpenReadAsync(archiveId).GetAwaiter().GetResult(), converter.CacheRoot);
                    if (rep.Repaired)
                    {
                        viewer = "docx"; repaired = true; repairNote = rep.Note;
                    }
                    else
                    {
                        viewer = "download";
                        reason = damageReason! + "；自动修复未成功（" + rep.Note + "），已改为下载";
                        guardDownload = true;
                    }
                }
            }
            catch { /* 体检失败不影响正常预览判断 */ }
        }
        // Excel 预探测（不再只看大文件）：
        //  ① @silurus/ooxml 的 25 万单元格上限编译在 WASM 里，超了浏览器只能报错 → 提前改下载；
        //  ② 现场实测（2026-09-22）：有个后缀是 .xlsx、内部其实是 Word 的文件（没有 xl/worksheets 部件），
        //     浏览器里就是**一片空白**，看着像预览坏了 → 这种情况下也明确改成"下载 + 原因"。
        // 注意用**扩展名**判断而不是 viewer：大文件在 ResolveViewer 里可能已经被判成 download，
        // 那样会绕过这段探测、丢掉"到底为什么不能看"的具体原因（现场实测 45MB Excel 就是这种情况）。
        var isSpreadsheet = name.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase)
                            || name.EndsWith(".xlsm", StringComparison.OrdinalIgnoreCase);
        if (isSpreadsheet)
        {
            try
            {
                await using var probeStream = await storage.OpenReadAsync(archiveId);
                var shape = ArchivePreviewService.ProbeXlsxShape(probeStream);
                if (!shape.HasSheetPart)
                {
                    viewer = "download";
                    reason = "该 .xlsx 里没有可读取的工作表（扩展名与实际格式可能不符，或文件损坏），已改为下载查看";
                    guardDownload = true;
                }
                else if (shape.Cells.HasValue && shape.Cells.Value > preview.MaxXlsxCells)
                {
                    viewer = "download";
                    reason = $"该 Excel 约 {shape.Cells.Value:N0} 个单元格，超过浏览器渲染上限（{preview.MaxXlsxCells:N0}），已改为下载";
                    guardDownload = true;
                }
            }
            catch { /* 探测失败不影响正常预览判断 */ }
        }
        // 浏览器内 WASM 引擎不支持的格式（老版 Office 二进制 .doc/.xls/.ppt、超大文件等）：
        // 交给**独立预览服务 DocPreview**（内部用 LibreOffice 转换）渲染，返回带令牌的会话 URL
        // —— iframe 无法携带自定义鉴权头，所以必须用"URL 自带票据"的这种形式。
        // 现场实测：.doc 归档项在 preview/info 里原本只给"下载"，而在线打开页（open）却能渲染，
        // 两边不一致；这里把独立预览服务接到 preview/info，让中心预览页与 SP 里点开看到一样的内容。
        string? sessionUrl = null;
        if (viewer == "download" && !guardDownload && docPreview is { Enabled: true })
        {
            try
            {
                var sessionTicket = preview.IssueTicket(archiveId, name, actor, TimeSpan.FromSeconds(docPreview.Options.SessionTtlSeconds));
                var baseUrl = docPreview.Options.PublicBaseUrl.TrimEnd('/');
                var readUrl = $"{baseUrl}/api/archive/preview/content/{Uri.EscapeDataString(archiveId)}/{Uri.EscapeDataString(name)}?t={Uri.EscapeDataString(sessionTicket)}";
                var session = await docPreview.CreateSessionAsync(name, readUrl, null, actor, "view", HttpContext.RequestAborted);
                if (session.Ok && !string.IsNullOrWhiteSpace(session.ViewerUrl))
                {
                    viewer = "docpreview";
                    sessionUrl = session.ViewerUrl;
                    reason = "该格式超出浏览器引擎能力，已交给独立预览服务（DocPreview，内部 LibreOffice 转换）渲染";
                }
            }
            catch { /* 独立预览服务不可用时保持"下载"降级 */ }
        }

        var ticket = preview.IssueTicket(archiveId, name, actor, null,
            repaired ? ArchivePreviewRepair.VariantRepair : "orig");
        var contentUrl = $"/api/archive/preview/content/{Uri.EscapeDataString(archiveId)}/{Uri.EscapeDataString(name)}?t={Uri.EscapeDataString(ticket)}";
        return Ok(new
        {
            archiveId,
            fileName = name,
            fileLength = item.FileLength,
            sha256 = item.Sha256,
            siteUrl = item.SiteUrl,
            originalUrl = item.OriginalUrl,
            viewer,
            reason,
            repaired,
            repairNote,
            previewUrl = contentUrl,
            downloadUrl = contentUrl + "&dl=1",
            officePdfUrl = $"/api/archive/preview/pdf/{Uri.EscapeDataString(archiveId)}/{Uri.EscapeDataString(name)}?t={Uri.EscapeDataString(ticket)}",
            converterEnabled = converter.Enabled,
            sessionUrl,
            expiresInMinutes = 30
        });
    }

    /// <summary>预览内容：票据校验后**流式**返回归档字节（支持 Range；dl=1 强制下载）。</summary>
    [HttpGet("preview/content/{archiveId}/{fileName?}")]
    [HttpHead("preview/content/{archiveId}/{fileName?}")]
    public async Task<IActionResult> PreviewContent(string archiveId, string? fileName, [FromQuery] string? t, [FromQuery] int dl = 0,
        [FromServices] ArchivePreviewService preview = null!, [FromServices] IArchiveStorage storage = null!,
        [FromServices] ArchivePreviewConverter converter = null!)
    {
        if (!preview.TryValidateTicket(t, archiveId, out var ticketUser, out _, out var variant))
            return StatusCode(403, new { message = "预览票据无效或已过期，请刷新页面重试" });
        var item = await _svc.GetItemAsync(archiveId);
        if (item == null) return NotFound(new { message = "归档项不存在" });
        var name = string.IsNullOrWhiteSpace(item.FileName) ? (fileName ?? archiveId) : item.FileName!;

        // 修复副本：内容来自"抢救重建"的临时文件，绝不回写归档原件
        if (string.Equals(variant, ArchivePreviewRepair.VariantRepair, StringComparison.OrdinalIgnoreCase))
        {
            var rep = ArchivePreviewRepair.TryRepairCached(item.Sha256!, name,
                () => storage.OpenReadAsync(archiveId).GetAwaiter().GetResult(), converter.CacheRoot);
            if (!rep.Repaired || rep.Content == null)
                return StatusCode(503, new { message = "修复副本不可用，请下载原文件" });
            await _svc.WriteOpenAuditAsync(archiveId, ticketUser, Request.Method, "PreviewRepaired", ClientIp, ClientUserAgent);
            Response.Headers["X-Archive-ReadOnly"] = "1";
            Response.Headers["X-Archive-Repaired"] = "1";
            Response.Headers["Content-Disposition"] = "inline; filename*=UTF-8''" + Uri.EscapeDataString("修复预览-" + name);
            return File(rep.Content, ArchivePreviewService.ContentTypeFor(name));
        }
        Stream stream;
        try { stream = await storage.OpenReadAsync(archiveId); }
        catch (FileNotFoundException) { return NotFound(new { message = "归档文件不存在" }); }
        catch (DirectoryNotFoundException) { return NotFound(new { message = "归档存储目录不存在" }); }

        await _svc.WriteOpenAuditAsync(archiveId, ticketUser, Request.Method, dl == 1 ? "PreviewDownload" : "Preview", ClientIp, ClientUserAgent);
        Response.Headers["X-Archive-ReadOnly"] = "1";
        Response.Headers["Accept-Ranges"] = "bytes";
        Response.Headers["Content-Disposition"] = (dl == 1 ? "attachment" : "inline") + "; filename*=UTF-8''" + Uri.EscapeDataString(name);
        return File(stream, ArchivePreviewService.ContentTypeFor(name), enableRangeProcessing: true);
    }

    /// <summary>
    /// Office → PDF 预览（走 LibreOffice 转换缓存）：转换好的 PDF 直接流式返回（支持 Range）；
    /// 未启用/转换失败返回 503，前端据此降级为"前端兜底渲染 / 直接下载"。
    /// </summary>
    [HttpGet("preview/pdf/{archiveId}/{fileName?}")]
    public async Task<IActionResult> PreviewOfficePdf(string archiveId, string? fileName, [FromQuery] string? t,
        [FromServices] ArchivePreviewService preview = null!, [FromServices] ArchivePreviewConverter converter = null!,
        [FromServices] IArchiveStorage storage = null!)
    {
        if (!preview.TryValidateTicket(t, archiveId, out var ticketUser, out _, out var variant))
            return StatusCode(403, new { message = "预览票据无效或已过期，请刷新页面重试" });
        var item = await _svc.GetItemAsync(archiveId);
        if (item == null) return NotFound(new { message = "归档项不存在" });
        if (!converter.Enabled) return StatusCode(503, new { message = "服务端转换未启用（未安装 LibreOffice），请使用前端兜底预览或下载", fallback = true });

        var name = string.IsNullOrWhiteSpace(item.FileName) ? (fileName ?? archiveId) : item.FileName!;
        string? pdf;
        try
        {
            pdf = await converter.GetOrConvertAsync(item.Sha256!, name, () => storage.OpenReadAsync(archiveId).GetAwaiter().GetResult(), HttpContext.RequestAborted);
        }
        catch (Exception ex)
        {
            return StatusCode(503, new { message = "转换失败：" + ex.Message, fallback = true });
        }
        if (pdf == null) return StatusCode(503, new { message = "该格式无法转换预览，请下载", fallback = true });

        await _svc.WriteOpenAuditAsync(archiveId, ticketUser, "PREVIEW-PDF", "PreviewPdf", ClientIp, ClientUserAgent);
        Response.Headers["X-Archive-ReadOnly"] = "1";
        Response.Headers["Accept-Ranges"] = "bytes";
        Response.Headers["Content-Disposition"] = "inline; filename*=UTF-8''" + Uri.EscapeDataString(Path.GetFileNameWithoutExtension(name) + ".pdf");
        return PhysicalFile(pdf, "application/pdf", enableRangeProcessing: true);
    }

    // ============================ DocPreview 独立预览服务对接（PRD v3.1）============================
    /// <summary>
    /// 判断这是不是"人在浏览器里点开"（而不是 Office 桌面端 / WebDAV 客户端来取字节）。
    /// Office 与 WebDAV 一般不会带 text/html，且 UA 有明显特征；只要命中任一特征就按原始字节返回。
    /// </summary>
    private static bool WantsBrowserPage(HttpRequest request)
    {
        var accept = request.Headers.Accept.ToString();
        var ua = request.Headers.UserAgent.ToString();
        if (!accept.Contains("text/html", StringComparison.OrdinalIgnoreCase)) return false;
        foreach (var marker in new[] { "Microsoft Office", "MSOffice", "WebDAV", "ms-word", "ms-excel", "ms-powerpoint", "Microsoft-WebDAV" })
            if (ua.Contains(marker, StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    /// <summary>
    /// 归档文件的"浏览器在线打开页"：内嵌独立 DocPreview 服务（查看器或编辑器）。
    /// 直接吐给用户一个页面，而不是让他下载——SP 里点占位就是这个入口。
    /// </summary>
    private static string BuildBrowserOpenPage(string archiveId, string name, Monitoring.Infrastructure.Entities.ArchiveItem item,
        DocPreviewSessionResult session, bool editEnabled, bool editMode)
    {
        string E(string? s) => System.Net.WebUtility.HtmlEncode(s ?? string.Empty);
        var rawUrl = $"/api/archive/open/{Uri.EscapeDataString(archiveId)}/{Uri.EscapeDataString(name)}?raw=1";
        var sizeText = item.FileLength > 0 ? (item.FileLength / 1048576.0).ToString("N2") + " MB" : "-";
        // 只读优先走 Rust 快速预览；编辑模式必须嵌完整编辑器页。
        var embedded = SelectEmbeddedUrl(session, editMode) ?? "";
        var body = session.Ok
            ? "<iframe class=\"frame\" src=\"" + E(embedded) + "\" title=\"" + E(name) + "\" allow=\"fullscreen\"></iframe>"
            : "<div class=\"card\"><div class=\"ico\">⚠️</div><h2>暂时无法在线预览</h2><p>" + E(session.Error) +
              "</p><p class=\"meta\">可以直接下载，或用 Office 打开原文件。</p>" +
              "<div class=\"actions\"><a class=\"btn primary\" href=\"" + E(rawUrl) + "\">下载 / 用 Office 打开</a></div></div>";
        var editBtn = editEnabled && session.Ok
            ? "<a class=\"btn\" href=\"?mode=edit\">✎ 编辑</a>"
            : "";
        var newTab = session.Ok && !string.IsNullOrEmpty(embedded)
            ? "<a class=\"btn\" href=\"" + E(embedded) + "\" target=\"_blank\" rel=\"noopener\">在新窗口打开</a>"
            : "";
        return $@"<!doctype html>
<html lang=""zh-CN""><head><meta charset=""utf-8""><meta name=""viewport"" content=""width=device-width,initial-scale=1"">
<title>{E(name)} · 归档在线打开</title>
<style>
 :root{{--b:#2f6feb;--bd:#e5e6eb;--tx:#1f2329;--tx2:#5c6270}}
 *{{box-sizing:border-box}} html,body{{height:100%;margin:0;font-family:""Microsoft YaHei"",""Segoe UI"",system-ui,Arial,sans-serif;color:var(--tx);background:#f5f6f8}}
 body{{display:flex;flex-direction:column}}
 header{{height:56px;flex:0 0 auto;display:flex;align-items:center;gap:10px;padding:0 14px;background:#fff;border-bottom:1px solid var(--bd)}}
 .name{{font-weight:600;font-size:14px;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;max-width:42vw}}
 .pill{{height:22px;padding:0 8px;border-radius:11px;background:#eaf1fe;color:#1f56b8;font-size:12px;font-weight:600;display:inline-flex;align-items:center}}
 .pill.gray{{background:#f2f3f5;color:var(--tx2)}}
 .spacer{{flex:1}}
 .btn{{height:32px;padding:0 12px;border:1px solid var(--bd);border-radius:6px;background:#fff;color:var(--tx2);text-decoration:none;display:inline-flex;align-items:center;gap:6px;font-size:13px}}
 .btn:hover{{background:#f7f8fa;color:var(--tx)}} .btn.primary{{background:var(--b);border-color:var(--b);color:#fff}}
 main{{flex:1;min-height:0;display:flex}} .frame{{flex:1;border:0;background:#fff}}
 .card{{margin:auto;background:#fff;border:1px solid var(--bd);border-radius:14px;padding:26px 30px;text-align:center;max-width:560px}}
 .card h2{{margin:10px 0 6px;font-size:16px}} .card p{{margin:0;color:var(--tx2);font-size:13px;line-height:1.7}} .meta{{margin-top:8px!important;color:#8a909d}}
 .actions{{margin-top:16px;display:flex;gap:8px;justify-content:center}} .ico{{font-size:30px}}
</style></head>
<body>
<header>
  <span class=""name"" title=""{E(name)}"">{E(name)}</span>
  <span class=""pill"">归档</span>
  <span class=""pill gray"">{E(sizeText)}</span>
  <span class=""pill gray"">{(editEnabled ? "可编辑" : "只读")}</span>
  <span class=""spacer""></span>
  {editBtn}
  <a class=""btn"" href=""{E(rawUrl)}"">下载 / 用 Office 打开</a>
  {newTab}
</header>
<main>{body}</main>
</body></html>";
    }

    internal static string? SelectEmbeddedUrl(DocPreviewSessionResult session, bool editMode)
    {
        if (!session.Ok) return null;
        return editMode
            ? session.EditorUrl ?? session.ViewerUrl
            : session.FastViewerUrl ?? session.ViewerUrl;
    }

    /// <summary>
    /// 把归档项交给独立 DocPreview 服务打开。本中心在这里扮演 PRD 里的"业务系统"：
    ///   ① 校验归档项与用户权限；② 签一张短时效票据；③ 提供带票据的**读流 URL**（编辑时再加写回 URL）；
    ///   ④ 调用 DocPreview `POST /api/sessions`；⑤ 把 viewerUrl/editorUrl 交给前端打开。
    /// 注意：DocPreview 是**服务端**来取流，所以 URL 用 PublicBaseUrl（文档服务可达地址），不是浏览器地址。
    /// </summary>
    [HttpPost("{archiveId}/docpreview")]
    public async Task<IActionResult> CreateDocPreviewSession(string archiveId, [FromQuery] string? mode,
        [FromServices] ArchivePreviewService preview = null!, [FromServices] ArchiveDocPreviewClient client = null!)
    {
        var item = await _svc.GetItemAsync(archiveId);
        if (item == null) return NotFound(new { message = "归档项不存在" });
        if (string.IsNullOrWhiteSpace(item.Sha256)) return BadRequest(new { message = "归档内容尚未完成校验，无法预览" });
        var actor = Actor;
        if (string.Equals(actor, "anonymous", StringComparison.OrdinalIgnoreCase)) return IdentityRequired();
        if (!await _svc.UserCanReadArchiveAsync(item, actor))
            return StatusCode(403, new { message = "用户无原文档库访问权限" });
        if (!client.Enabled)
            return StatusCode(503, new { message = "未启用 DocPreview 对接（appsettings: DocPreview:Enabled/BaseUrl/ApiKey/PublicBaseUrl）" });

        var options = client.Options;
        var wantEdit = string.Equals(mode, "edit", StringComparison.OrdinalIgnoreCase);
        if (wantEdit && !options.EditEnabled)
            return StatusCode(403, new { message = "服务端未开启编辑写回（DocPreview:EditEnabled=false）" });

        var name = string.IsNullOrWhiteSpace(item.FileName) ? archiveId : item.FileName!;
        var ticket = preview.IssueTicket(archiveId, name, actor, TimeSpan.FromSeconds(options.SessionTtlSeconds));
        var baseUrl = options.PublicBaseUrl.TrimEnd('/');
        var readUrl = $"{baseUrl}/api/archive/preview/content/{Uri.EscapeDataString(archiveId)}/{Uri.EscapeDataString(name)}?t={Uri.EscapeDataString(ticket)}";
        var writeUrl = wantEdit
            ? $"{baseUrl}/api/archive/preview/writeback/{Uri.EscapeDataString(archiveId)}?t={Uri.EscapeDataString(ticket)}"
            : null;

        var session = await client.CreateSessionAsync(name, readUrl, writeUrl, actor, wantEdit ? "edit" : "view", HttpContext.RequestAborted);
        if (!session.Ok)
            return StatusCode(502, new { message = "创建 DocPreview 会话失败", detail = session.Error, docPreview = options.BaseUrl });

        await _svc.WriteOpenAuditAsync(archiveId, actor, "DocPreview",
            wantEdit ? "DocPreviewEdit" : "DocPreviewView", ClientIp, ClientUserAgent);

        return Ok(new
        {
            archiveId,
            name,
            mode = wantEdit ? "edit" : "view",
            viewerUrl = session.ViewerUrl,
            fastViewerUrl = session.FastViewerUrl,
            editorUrl = session.EditorUrl,
            token = session.Token,
            docPreview = options.BaseUrl,
            editSupported = options.EditEnabled
        });
    }

    /// <summary>
    /// DocPreview 的写回入口（PRD §9：归档中心自己决定版本与并发，DocPreview 不做审批）。
    /// 安全与可回溯：票据校验 → 旧内容**留备份** → staging 写入 → 提交 → 更新长度/SHA256 → 事件 + 审计。
    /// </summary>
    [HttpPut("preview/writeback/{archiveId}")]
    [RequestSizeLimit(524_288_000)]
    public async Task<IActionResult> DocPreviewWriteback(string archiveId, [FromQuery] string? t,
        [FromServices] ArchivePreviewService preview = null!)
    {
        try
        {
            return await DocPreviewWritebackCore(archiveId, t, preview);
        }
        catch (Exception ex)
        {
            // 诊断期：把异常原样回传（stdout 日志会被二进制内容冲乱，这里直接给调用方看）
            return StatusCode(500, new
            {
                message = "写回归档失败：" + ex.Message,
                type = ex.GetType().FullName,
                frames = (ex.StackTrace ?? "").Split('\n').Select(l => l.Trim()).Take(8)
            });
        }
    }

    private async Task<IActionResult> DocPreviewWritebackCore(string archiveId, string? t, ArchivePreviewService preview)
    {
        // 写回必须是**原始字节**。若调用方用表单/多部分提交，ASP.NET Core 的表单读取器会先把 body 读走，
        // 表现为"小 body 报内容为空、大 body 直接 500"，非常难查（现场实际踩到过）。这里提前给出明确错误。
        var contentType = Request.ContentType ?? string.Empty;
        if (contentType.Contains("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase) ||
            contentType.Contains("multipart/form-data", StringComparison.OrdinalIgnoreCase))
        {
            return StatusCode(415, new
            {
                message = "写回接口要求以原始字节提交：请使用 Content-Type: application/octet-stream（或对应的 OOXML 类型），不要用表单提交"
            });
        }

        if (!preview.TryValidateTicket(t, archiveId, out var user, out _, out _))
            return StatusCode(403, new { message = "写回票据无效或已过期，请重新打开编辑页" });
        var item = await _svc.GetItemAsync(archiveId);
        if (item == null) return NotFound(new { message = "归档项不存在" });
        if (!await _svc.UserCanReadArchiveAsync(item, user))
            return StatusCode(403, new { message = "用户已无原文档库访问权限，拒绝写回" });

        byte[] content;
        using (var ms = new MemoryStream())
        {
            await Request.Body.CopyToAsync(ms, HttpContext.RequestAborted);
            content = ms.ToArray();
        }
        if (content.Length == 0) return BadRequest(new { message = "写回内容为空" });

        var baseSha = Request.Headers.TryGetValue("X-Base-Sha256", out var b) ? b.ToString() : null;
        var result = await _svc.WriteBackArchiveContentAsync(archiveId, content, user, baseSha, ClientIp);
        if (!result.Ok) return StatusCode(result.Status, new { message = result.Message });

        return Ok(new
        {
            ok = true,
            archiveId,
            size = result.Size,
            previousSize = result.PreviousSize,
            sizeRatio = Math.Round(result.SizeRatio, 2),
            sizeWarning = result.SizeWarning,
            normalizedEntries = result.NormalizedEntries,
            normalizedSavedBytes = result.NormalizedSavedBytes,
            normalizeNote = result.NormalizeNote,
            sha256 = result.Sha256,
            previousSha256 = result.PreviousSha256,
            backupPath = result.BackupPath
        });
    }

    /// <summary>预热预览缓存（管理端/后台可用）：提前把 Office 转成 PDF，用户点开即秒开（大文件尤其明显）。</summary>
    [HttpPost("preview/warm/{archiveId}")]
    public async Task<IActionResult> PreviewWarm(string archiveId, [FromServices] ArchivePreviewConverter converter = null!,
        [FromServices] IArchiveStorage storage = null!)
    {
        if (!IsSystemAdmin) return ForbiddenResult();
        var item = await _svc.GetItemAsync(archiveId);
        if (item == null) return NotFound(new { message = "归档项不存在" });
        if (!converter.Enabled) return StatusCode(503, new { message = "服务端转换未启用" });
        var hit = converter.TryGetCached(item.Sha256!);
        if (hit != null) return Ok(new { warmed = true, cached = true });
        var name = string.IsNullOrWhiteSpace(item.FileName) ? archiveId : item.FileName!;
        var pdf = await converter.GetOrConvertAsync(item.Sha256!, name, () => storage.OpenReadAsync(archiveId).GetAwaiter().GetResult(), HttpContext.RequestAborted);
        return pdf == null ? StatusCode(503, new { message = "转换失败或格式不支持" }) : Ok(new { warmed = true, cached = false });
    }

    /// <summary>
    /// 管理中心"选择归档目录"的目录树：**所有网站集 → 嵌套目录**（Agent 采集，不要求先扫描）。
    /// 现场口径：用户要能"打开 SP 中所有网站集的树结构，然后选一个目录"。
    /// </summary>
    [HttpGet("sites/tree")]
    public async Task<IActionResult> SiteCollectionTree([FromQuery] string? siteUrl, [FromQuery] string? keyword)
        => Ok(await _svc.GetSiteTreeAsync(siteUrl, keyword));

    /// <summary>PRD v3 R4：扫描进度与历史（最近 N 轮 FastScan run：候选/复核通过/拒绝/入队/耗时）。</summary>
    [HttpGet("scan-runs")]
    public async Task<IActionResult> ScanRuns([FromQuery] int take = 20)
        => Ok(await _svc.GetScanRunsAsync(take));

    /// <summary>PRD v3 R12：待处置清单（到期 + 无法务保全）。</summary>
    [HttpGet("disposition/pending")]
    public async Task<IActionResult> DispositionPending([FromQuery] int take = 100)
        => Ok(await _svc.GetDispositionPendingAsync(take));

    /// <summary>PRD v3 R12：执行到期处置（不可逆；必须 confirm=DELETE；仅 SystemAdmin）。</summary>
    [HttpPost("disposition/execute")]
    public async Task<IActionResult> DispositionExecute([FromBody] DispositionRequest req)
    {
        if (!IsSystemAdmin) return ForbiddenResult();
        var (kind, payload) = await _svc.ExecuteDispositionAsync(req, Actor);
        return kind switch
        {
            "ConfirmRequired" => BadRequest(new { message = "不可逆操作：需要在 confirm 字段显式传入 DELETE" }),
            "NoTargets" => BadRequest(new { message = "archiveIds 不能为空" }),
            _ => Ok(payload)
        };
    }

    private IActionResult IdentityRequired()
        => StatusCode(403, new { message = "请由管理页面进入并提供当前操作者身份" });

    [HttpPost("items/{archiveId}/approve")]
    public async Task<IActionResult> Approve(string archiveId)
        => await _svc.ApproveAsync(archiveId, Actor) ? Ok() : NotFound();

    /// <summary>批量审批（专业产品支持一次处理大量候选）。</summary>
    [HttpPost("items/batch-approve")]
    public async Task<IActionResult> BatchApprove([FromBody] BatchArchiveRequest req)
    {
        if (req?.ArchiveIds is not { Count: > 0 }) return BadRequest(new { message = "archiveIds 不能为空" });
        return Ok(await _svc.BatchApproveAsync(req.ArchiveIds, Actor));
    }

    /// <summary>批量创建归档任务。</summary>
    [HttpPost("jobs/batch")]
    public async Task<IActionResult> BatchCreateJobs([FromBody] BatchArchiveRequest req)
    {
        if (req?.ArchiveIds is not { Count: > 0 }) return BadRequest(new { message = "archiveIds 不能为空" });
        return Ok(await _svc.BatchCreateJobAsync(req.ArchiveIds, Actor));
    }

    /// <summary>归档成效报表：总量、释放空间、按策略/站点汇总。</summary>
    [HttpGet("summary")]
    public async Task<IActionResult> Summary() => Ok(await _svc.GetSummaryAsync());

    [HttpPost("jobs")]
    public async Task<IActionResult> CreateJob([FromBody] CreateJobRequest req)
    {
        var job = await _svc.CreateArchiveJobAsync(req.ArchiveId, Actor);
        return job == null ? NotFound() : Ok(new { jobId = job.Id, job.Status });
    }

    [HttpGet("jobs/{id:long}")]
    public async Task<IActionResult> Job(long id)
    {
        var job = await _svc.GetJobAsync(id);
        return job == null ? NotFound() : Ok(job);
    }

    [HttpPost("items/{archiveId}/restore")]
    public async Task<IActionResult> Restore(string archiveId, [FromBody] RestoreRequest? req)
    {
        var (ok, error, job) = await _svc.RequestRestoreAsync(archiveId, Actor, req?.ConflictMode);
        if (!ok) return BadRequest(new { message = error });
        return Ok(new { jobId = job!.Id, job.Status });
    }

    /// <summary>单进程执行任务（演示/验收用，模拟 Agent 执行后回写状态）。</summary>
    [HttpPost("jobs/{id:long}/execute")]
    public async Task<IActionResult> Execute(long id)
    {
        var outcome = await _svc.ExecuteJobInProcessAsync(id, Actor);
        if (outcome == null) return NotFound();
        return Ok(new { outcome.Success, code = outcome.Code.ToString(), outcome.Message, status = outcome.NewStatus.ToString(), outcome.Sha256, outcome.ShortcutUrl, outcome.RestoredServerRelativeUrl });
    }

    private static string ContentTypeFor(string fileName)
    {
        return Path.GetExtension(fileName).ToLowerInvariant() switch
        {
            ".doc" => "application/msword",
            ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            ".docm" => "application/vnd.ms-word.document.macroEnabled.12",
            ".xls" => "application/vnd.ms-excel",
            ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            ".xlsm" => "application/vnd.ms-excel.sheet.macroEnabled.12",
            ".ppt" => "application/vnd.ms-powerpoint",
            ".pptx" => "application/vnd.openxmlformats-officedocument.presentationml.presentation",
            ".pptm" => "application/vnd.ms-powerpoint.presentation.macroEnabled.12",
            ".pdf" => "application/pdf",
            ".txt" => "text/plain",
            ".csv" => "text/csv",
            ".zip" => "application/zip",
            _ => "application/octet-stream"
        };
    }
}

/// <summary>Archive Agent 协议（设计文档 29.14）。需 Agent Token。</summary>
[ApiController]
[Route("api/archive/agent")]
public sealed class ArchiveAgentController : ApiControllerBase
{
    private readonly ArchiveService _svc;
    private readonly AgentAuthService _auth;
    public ArchiveAgentController(ArchiveService svc, AgentAuthService auth) { _svc = svc; _auth = auth; }

    private async Task<bool> AuthOk() => await _auth.ValidateAsync(AgentToken);

    [HttpPost("heartbeat")]
    public async Task<IActionResult> Heartbeat([FromBody] ArchiveHeartbeatRequest req)
    {
        if (!await AuthOk()) return Unauthorized();
        await _svc.ArchiveAgentHeartbeatAsync(req);
        return Ok();
    }

    [HttpPost("jobs/claim")]
    public async Task<IActionResult> Claim([FromBody] ClaimRequest req)
    {
        if (!await AuthOk()) return Unauthorized();
        var (kind, job) = await _svc.ClaimJobAsync(req);
        return kind switch
        {
            // PRD V1.1 R2：Agent 绑定网站集与中心登记不一致——拒绝领取，前端显示 ConfigMismatch
            "ConfigMismatch" => Conflict(new { kind = "ConfigMismatch", message = "Agent 绑定的网站集与中心登记不一致，请检查 archiveagent.config.json 的 SiteUrl" }),
            "None" => NoContent(),
            _ => Ok(job)
        };
    }

    // —— PRD v3 R4/R5：FastScan 策略下发 + 结果上报 + SOM 复核 ——

    [HttpGet("policies")]
    public async Task<IActionResult> Policies([FromQuery] string? siteUrl)
    {
        if (!await AuthOk()) return Unauthorized();
        return Ok(await _svc.GetAgentPoliciesAsync(siteUrl));
    }

    [HttpPost("scan/fast")]
    public async Task<IActionResult> FastScan([FromBody] FastScanUploadRequest req)
    {
        if (!await AuthOk()) return Unauthorized();
        var (kind, payload) = await _svc.UploadFastScanAsync(req);
        return kind switch
        {
            "PolicyNotFound" => NotFound(new { kind, message = "策略不存在" }),
            "SiteMismatch" => Conflict(new { kind, message = "上报站点与策略范围不一致" }),
            _ => Ok(payload)
        };
    }

    [HttpPost("scan/review")]
    public async Task<IActionResult> ScanReview([FromBody] ScanReviewRequest req)
    {
        if (!await AuthOk()) return Unauthorized();
        var (kind, payload) = await _svc.SubmitScanReviewAsync(req);
        return kind switch
        {
            _ => Ok(payload)
        };
    }

    /// <summary>
    /// PRD v3 R1（现场口径对齐，2026-09-19）：Agent 上报"网站集目录树"，
    /// 管理中心据此让用户**直接挑目录**（不用先扫描）。整片覆盖：同一 siteUrl 的老节点会被替换。
    /// </summary>
    [HttpPost("tree")]
    public async Task<IActionResult> SiteTree([FromBody] SiteTreePushRequest req)
    {
        if (!await AuthOk()) return Unauthorized();
        return Ok(await _svc.PushSiteTreeAsync(req));
    }

    /// <summary>PRD v3 R3：独立访问采集组件上报访问汇总（幂等 upsert）。</summary>
    [HttpPost("access/push")]
    public async Task<IActionResult> AccessPush([FromBody] AccessPushRequest req)
    {
        if (!await AuthOk()) return Unauthorized();
        return Ok(await _svc.PushAccessSummariesAsync(req));
    }

    /// <summary>
    /// 用户级访问热度上报（IIS 日志口径的"谁看了哪个文档"→ sp_view_access）。
    /// 与审计 View 共用聚合键，两个来源合并计数不重复。
    /// </summary>
    [HttpPost("view-access/push")]
    public async Task<IActionResult> ViewAccessPush([FromBody] ViewAccessPushRequest req)
    {
        if (!await AuthOk()) return Unauthorized();
        return Ok(await _svc.PushViewAccessAsync(req));
    }

    /// <summary>PRD v3 R8：只读代理模块上报"写请求被拒绝"（进打开审计）。</summary>
    [HttpPost("online-open/denied")]
    public async Task<IActionResult> OnlineOpenDenied([FromBody] OpenDeniedRequest req)
    {
        if (!await AuthOk()) return Unauthorized();
        await _svc.WriteOpenAuditAsync(req.ArchiveId, req.Actor ?? req.Method, req.Method ?? "PUT",
            "DeniedWrite", ClientIp, ClientUserAgent);
        return Ok(new { recorded = true });
    }

    [HttpPost("jobs/{id:long}/progress")]
    public async Task<IActionResult> Progress(long id, [FromBody] JobProgressRequest req)
    {
        if (!await AuthOk()) return Unauthorized();
        return await _svc.JobProgressAsync(id, req) ? Ok() : NotFound();
    }

    [HttpPost("jobs/{id:long}/complete")]
    public async Task<IActionResult> Complete(long id, [FromBody] JobCompleteRequest req)
    {
        if (!await AuthOk()) return Unauthorized();
        return await _svc.JobCompleteAsync(id, req, Actor) ? Ok() : NotFound();
    }

    [HttpPost("jobs/{id:long}/fail")]
    public async Task<IActionResult> Fail(long id, [FromBody] JobFailRequest req)
    {
        if (!await AuthOk()) return Unauthorized();
        return await _svc.JobFailAsync(id, req, Actor) ? Ok() : NotFound();
    }
}
