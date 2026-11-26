using System.ComponentModel.DataAnnotations;
using System.Text.Json;

namespace Monitoring.Api.Contracts;

// 说明：[ApiController] 会在模型验证失败时自动返回 400。
// 非空引用类型已隐含 Required，这里显式补充长度/范围约束，拒绝畸形输入。
// 注意：record 的验证注解必须放在主构造参数上（ASP.NET Core 8 不接受 [property:] 形式）。

// —— 采集接收（设计文档 8.1 / 13.1）——
public sealed record IngestBatchRequest(
    [Required, MaxLength(64)] string BatchId,
    [MaxLength(100)] string? AgentId,
    [Required] List<IngestItem> Items);

public sealed record IngestItem(
    [Required, MaxLength(50)] string Type,
    JsonElement Payload);

public sealed record IngestResult(int Accepted, int Rejected, bool Duplicate);

// —— Agent 心跳（13.2）——
public sealed record HeartbeatRequest(
    [Required, MaxLength(100)] string AgentId,
    [Required, MaxLength(200)] string ServerName,
    [MaxLength(50)] string? AgentVersion,
    [MaxLength(50)] string? ServerRole,
    [MaxLength(50)] string? Status,
    [MaxLength(2000)] string? LastError,
    double? AgentCpuPercent = null,
    long? AgentPrivateMemoryMb = null,
    bool? AgentResourceLimited = null,
    long? IisUnreadBytes = null,
    long? UlsUnreadBytes = null,
    int? IisCursorLagSeconds = null,
    int? UlsCursorLagSeconds = null,
    long? SpoolBytes = null,
    int? SpoolBatchCount = null,
    long? IisLinesProcessed = null,
    long? IisBytesProcessed = null,
    long? UlsLinesProcessed = null,
    long? UlsBytesProcessed = null,
    long? AppliedConfigVersion = null,
    [MaxLength(50)] string? ServiceState = null,
    // 这里**不加 MaxLength**：超长会被模型校验直接 400，而 agent 只有在心跳成功时才会清除阻塞原因，
    // 于是“原因太长”会永久打死心跳（现场实测采集停摆 1 天）。改为入库前截断。
    string? IdentityBlockReason = null,
    AgentModuleStatusDto[]? Modules = null);

// —— 模块化控制（总 PRD v2 第 9 章，R1）——
public sealed record AgentModuleStatusDto(
    [MaxLength(50)] string ModuleKey,
    bool LocalEnabled,
    bool AllowRemoteOverride,
    [MaxLength(20)] string RemoteOverrideMode,
    bool EffectiveEnabled,
    [MaxLength(20)] string ConfigSource,
    [MaxLength(30)] string? RemoteControlState,
    [MaxLength(30)] string RuntimeState,
    // —— 运行健康明细（2026-09-23 补齐）——
    // Agent/SqlCollector 其实**一直在上报**这些字段，但 DTO 里没有 → 模型绑定直接丢弃 →
    // agent_module_runtime_status 的 last_success_utc / consecutive_failures / last_error_code 永远为 NULL，
    // 管理页"运行状态"列下的错误码永远不显示，运维看不到模块为什么坏（只有开关，没有诊断）。
    int? ConsecutiveFailures = null,
    DateTime? LastSuccessUtc = null,
    DateTime? LastAttemptUtc = null,
    DateTime? NextAttemptUtc = null,
    // 这里**不加 MaxLength**（2026-09-23 现场实测教训）：Agent/SqlCollector 上报的错误码可能是一整段
    // 异常文本，加上长度限制会让**整条心跳**被模型校验打回 400
    //   {"errors":{"Modules[0].LastErrorCode":["...maximum length of '60'"]}}
    // 后果是心跳彻底失效、模块状态停更（比"少显示一个错误码"严重得多）。
    // 与心跳里 IdentityBlockReason 的处理保持一致：入库前按列宽截断即可。
    string? LastErrorCode = null,
    string? LastErrorMessage = null);

public sealed record SetModuleRequest(
    [MaxLength(20)] string RemoteOverrideMode,   // Inherit / Enabled / Disabled
    [MaxLength(500)] string Reason,
    long ExpectedVersion = 0,                    // 乐观并发：与当前 desiredConfigVersion 不一致返回 409
    string? SettingsJson = null);                // 仅白名单非敏感参数

// —— 预警处理（13.4）——
public sealed record AckRequest([MaxLength(1000)] string? Comment);
public sealed record CloseRequest([MaxLength(1000)] string? Reason);

// —— 规则配置（13.5）——
public sealed record RuleUpdateRequest(
    double? YellowThreshold,
    double? RedThreshold,
    [Range(0, 1440)] int? DurationMinutes,
    [Range(0, 10080)] int? SilenceMinutes,
    bool? Enabled);

// —— 归档策略（29.14 / PRD v3 R1–R3 条件全集）——
// 注意：这里必须覆盖"前端策略表单/PRD 条件"的全部字段。曾经只放了 MinFileSizeMb 等少数几项，
// 导致 UI 上能填的"最大文件大小 / 创建超过天数 / 最近未访问 / 窗口内访问次数 / 仅从未访问 /
// 文档库范围 / 执行窗口 / 占位模式 / 只读在线打开"在保存时被 JSON 绑定静默丢弃（真机复现：
// PUT maxFileSizeMb=12 后 archive_policy.max_file_size_mb 仍为 NULL，14 万文件站点扫描把 50MB
// 文件也纳入了 5–12MB 窗口）。
public sealed record PolicyRequest(
    [Required, MaxLength(200)] string Name,
    [MaxLength(500)] string? ScopeSiteUrl,
    [MaxLength(1000)] string? FolderPath,
    [Range(0, 36500)] int? LastModifiedDays,
    [Range(0, 1024 * 1024)] int? MinFileSizeMb,
    [MaxLength(2000)] string? IncludeExtensions,
    [MaxLength(2000)] string? ExcludePaths,
    bool RequireApproval,
    [Range(0, 36500)] int? RetentionDays = null,
    [MaxLength(30)] string? DispositionAction = "None",
    bool AutoArchive = false,
    // PRD v3 A22：策略启停开关。null = 更新时保持原值（老客户端不带该字段时行为不变）
    bool? Enabled = null,
    // —— 以下为 PRD v3 条件全集补充字段（追加在末尾，保持既有位置参数调用不破）——
    // 语义与既有字段一致：显式传值即覆盖，传 null 即清空（前端表单每次提交全量字段）。
    [MaxLength(1000)] string? ScopeListUrl = null,
    [Range(0, 1024 * 1024)] int? MaxFileSizeMb = null,
    [Range(0, 36500)] int? CreatedDays = null,
    [Range(0, 36500)] int? LastAccessDays = null,
    [Range(1, 3650)] int? AccessWindowDays = null,
    [Range(0, 1000000)] int? MaxAccessCountInWindow = null,
    bool? NeverAccessedOnly = null,
    [MaxLength(50)] string? ScheduleWindow = null,
    [MaxLength(30)] string? PlaceholderMode = null,
    bool? OnlineOpenEnabled = null);

// —— 维护窗口 / 临时静默 ——
public sealed record MaintenanceWindowRequest(
    [Required, MaxLength(200)] string Name,
    [MaxLength(50)] string? ScopeObjectType,
    long? ScopeObjectId,
    DateTime StartUtc,
    DateTime EndUtc,
    [MaxLength(500)] string? Reason);

public sealed record SilenceRequest(
    [Required, MaxLength(50)] string ObjectType,
    long? ObjectId,
    [Range(1, 720)] int? Hours,
    [MaxLength(500)] string? Reason);

public sealed record RestoreRequest([MaxLength(50)] string? ConflictMode);
public sealed record CreateJobRequest([Required, MaxLength(64)] string ArchiveId);
public sealed record BatchArchiveRequest([Required] List<string> ArchiveIds);

// —— 归档存储设置（可在线编辑的安全子集；加密密钥不在此处，仅走配置/密钥库）——
public sealed record ArchiveSettingsRequest(
    [MaxLength(30)] string? Backend,          // Local | AzureBlob
    [MaxLength(500)] string? StorageRoot,     // Local 根目录 / SMB UNC
    [MaxLength(200)] string? AzureContainer,  // AzureBlob 容器
    [MaxLength(500)] string? RestoreUrlBase,  // 用户端还原页基址
    [MaxLength(500)] string? OpenUrlBase);    // 归档文件只读打开入口基址（占位 OpenUrl）

// —— 邮件通知设置（DB 覆盖层，可在线编辑；密码 PUT 留空=保留原值）——
public sealed record NotificationRecipientDto(
    [Required, MaxLength(200)] string Email,
    [MaxLength(100)] string? DisplayName,
    [MaxLength(20)] string? MinLevel,          // Yellow | Red
    [MaxLength(20)] string? ObjectTypeFilter,  // Site | DB | Server；null=全部
    int? EscalateAfterMinutes);                // 升级层级：持续 N 分钟未恢复才通知此人（0=立即）
public sealed record NotificationSettingsRequest(
    bool? Enabled,
    [MaxLength(200)] string? SmtpHost,
    int? SmtpPort,
    bool? UseSsl,
    [MaxLength(200)] string? Username,
    [MaxLength(500)] string? Password,         // 留空=保留原密码；不回显
    [MaxLength(200)] string? FromAddress,
    [MaxLength(200)] string? FromName,
    [MaxLength(500)] string? PlatformUrl,
    List<NotificationRecipientDto>? Recipients);
public sealed record NotificationTestRequest([MaxLength(200)] string? To);

// —— Archive Agent 协议（29.14；PRD V1.1 扩展：site 绑定 + worker 级心跳）——
public sealed record ArchiveHeartbeatRequest(
    [Required, MaxLength(100)] string AgentId,
    [MaxLength(50)] string? Version,
    [MaxLength(50)] string? Status,
    [MaxLength(1000)] string? SiteUrl,
    [MaxLength(200)] string? MachineName,
    // PRD v3 R6：一机一 Agent 绑定多个网站集（兼容旧版只报 SiteUrl）
    List<string>? SiteUrls,
    [MaxLength(50)] string? AgentRole,
    [Range(15, 3600)] int? WorkerLeaseSeconds,
    List<WorkerHeartbeatDto>? Workers);

/// <summary>worker 槽位心跳（身份 = AgentId:Slot；site 归属随 Agent 心跳一并上报）。</summary>
public sealed record WorkerHeartbeatDto(
    [Range(1, 64)] int Slot,
    [MaxLength(30)] string? Status,          // Running / Idle / Claiming / Stale / Offline
    long? CurrentJobId,
    long? ProcessedBytes,
    long? BytesPerSecond,
    int? SuccessCount,
    int? FailureCount,
    [MaxLength(2000)] string? LastError);

public sealed record ClaimRequest(
    [Required, MaxLength(100)] string AgentId,
    [MaxLength(1000)] string? SiteUrl,
    // PRD v3 R6：按已登记网站集集合领取（为空时回退 SiteUrl / 全局池，兼容旧版）
    List<string>? SiteUrls,
    [Range(30, 3600)] int? LeaseSeconds,
    [Range(1, 100)] int? Max);

// —— PRD v3 R4/R5：FastScan（内容库直读发现）与 SOM 复核协议 ——

/// <summary>清理离线 Agent 登记行的请求（阈值分钟；仅 SystemAdmin）。</summary>
public sealed record AgentPruneRequest([Range(1, 525600)] int? OlderThanMinutes = 60);

// —— 管理中心"选择归档目录"用的目录树（Agent → 中心，2026-09-19 新增）——

/// <summary>
/// Agent 上报一个网站集的目录树（整片覆盖：中心按 siteUrl 先删后插，目录消失会自动同步）。
/// 数据来源：配置库 SiteMap（全部网站集）+ 内容库 AllDocs(DISTINCT DirName) / Lists(文档库根)。
/// </summary>
public sealed record SiteTreePushRequest(
    [Required, MaxLength(100)] string AgentId,
    [Required, MaxLength(1000)] string SiteUrl,
    [MaxLength(1000)] string? SitePath,
    List<SiteTreeFolderDto>? Folders);

/// <summary>目录节点：path 为 server-relative 路径；fileCount 仅内部预估用，页面不展示。</summary>
public sealed record SiteTreeFolderDto(
    [Required, MaxLength(1000)] string Path,
    [MaxLength(260)] string? Name,
    int FileCount);

/// <summary>下发到 Agent 的归档策略（只含扫描判定所需字段；策略唯一真相源仍在中心配置页）。</summary>
public sealed record AgentPolicyDto(
    long PolicyId,
    string? Name,
    string? ScopeSiteUrl,
    string? FolderPath,
    string? ScopeListUrl,
    int? LastModifiedDays,
    int? CreatedDays,
    int? LastAccessDays,
    int? AccessWindowDays,
    int? MaxAccessCountInWindow,
    bool NeverAccessedOnly,
    int? MinFileSizeMb,
    int? MaxFileSizeMb,
    string? IncludeExtensions,
    string? ExcludePaths,
    bool ExcludeProtected,
    bool ExcludeSystemPaths,
    bool RequireApproval,
    bool AutoArchive,
    int? RetentionDays);

/// <summary>FastScan 结果批次上报（Agent → 中心）。同 runId + 规范化 URL 幂等。</summary>
public sealed record FastScanUploadRequest(
    [Required, MaxLength(100)] string AgentId,
    [Required] Guid RunId,
    [Required, MaxLength(1000)] string SiteUrl,
    long PolicyId,
    [MaxLength(2000)] string? WatermarkDirName,
    [MaxLength(260)] string? WatermarkLeafName,
    List<FastScanItemDto>? Items);

public sealed record FastScanItemDto(
    [MaxLength(2000)] string? DirName,
    [MaxLength(260)] string LeafName,
    int Type,
    long Length,
    DateTime? ModifiedUtc,
    DateTime? CreatedUtc,
    [MaxLength(500)] string? HitReason);

/// <summary>SOM 复核结果上报（Agent → 中心）：只有 Verified 才允许建 archive_item/archive_job。</summary>
public sealed record ScanReviewRequest(
    [Required, MaxLength(100)] string AgentId,
    [Required] Guid RunId,
    List<ScanReviewDecisionDto>? Decisions);

public sealed record ScanReviewDecisionDto(
    [MaxLength(2000)] string Url,
    [MaxLength(30)] string Status,
    [MaxLength(500)] string? Error);

// —— PRD v3 R3：访问热度（独立采集组件 → 中心） ——

/// <summary>采集组件上报：一批按文档的访问汇总 + 采集水位/可信起点。</summary>
public sealed record AccessPushRequest(
    [Required, MaxLength(100)] string CollectorId,
    [MaxLength(20)] string? Source,
    [Required, MaxLength(1000)] string SiteUrl,
    DateTime? WatermarkUtc,
    DateTime? TrustedSinceUtc,
    [MaxLength(1000)] string? LastError,
    List<AccessSummaryDto>? Items);

public sealed record AccessSummaryDto(
    [Required, MaxLength(2000)] string DocUrl,
    DateTime? LastAccessUtc,
    DateTime? LastViewUtc,
    DateTime? LastWriteUtc,
    int AccessCount30d,
    int AccessCount180d,
    int AccessCount365d);

/// <summary>
/// 用户级访问热度上报（IIS 日志口径的"谁看了哪个文档"）。
///
/// 现场缺口（2026-09-22）：`sp_view_access` 只由 SharePoint 审计 View 事件产生，
/// 而现场实测直接下载/预览**不产生 View 审计** → 表长期为空、"访问热度"页签永久空态。
/// IIS 日志里有认证用户名（cs-username），所以由 Access.Collector 聚出这份数据补齐。
/// 合并键与审计口径完全一致（siteId|user|doc|yyyyMMdd），两来源天然合并、不会重复计数。
/// </summary>
public sealed record ViewAccessPushRequest(
    [Required, MaxLength(100)] string CollectorId,
    [MaxLength(20)] string? Source,
    [Required, MaxLength(1000)] string SiteUrl,
    List<ViewAccessItemDto>? Items);

public sealed record ViewAccessItemDto(
    [Required, MaxLength(256)] string UserLogin,
    [Required, MaxLength(2000)] string DocUrl,
    DateTime AccessDate,
    int AccessCount,
    DateTime FirstAtUtc,
    DateTime LastAtUtc);

/// <summary>PRD v3 R8：WFE 只读代理模块上报"有人试图写归档文档"（用于打开审计与运维告警）。</summary>
public sealed record OpenDeniedRequest(
    [Required, MaxLength(64)] string ArchiveId,
    [MaxLength(20)] string? Method,
    [MaxLength(2000)] string? Url,
    [MaxLength(200)] string? Actor);

/// <summary>PRD v3 R12：到期处置执行请求（不可逆，必须显式确认）。</summary>
public sealed record DispositionRequest(
    List<string>? ArchiveIds,
    /// <summary>必须等于 "DELETE" 才执行；防止误点造成不可逆删除。</summary>
    [MaxLength(20)] string? Confirm,
    [MaxLength(200)] string? Actor);

/// <summary>PRD v3 R8 降级链：按需水合（打开时先还原回文档库）。</summary>
public sealed record RecallRequest(
    [Required, MaxLength(64)] string ArchiveId,
    [MaxLength(20)] string? ConflictMode);

public sealed record JobProgressRequest(
    [MaxLength(100)] string? AgentId,
    [Range(0, int.MaxValue)] int ClaimVersion,
    [Range(0, long.MaxValue)] long BytesProcessed,
    [MaxLength(500)] string? Note);

public sealed record JobCompleteRequest(
    [MaxLength(100)] string? AgentId,
    [Range(0, int.MaxValue)] int ClaimVersion,
    [MaxLength(64)] string? Sha256,
    [MaxLength(1000)] string? StoragePath,
    [MaxLength(1000)] string? ManifestPath,
    [MaxLength(1000)] string? ShortcutUrl,
    [MaxLength(1000)] string? RestoredUrl);

public sealed record JobFailRequest(
    [MaxLength(100)] string? AgentId,
    [Range(0, int.MaxValue)] int ClaimVersion,
    [Required, MaxLength(100)] string ErrorCode,
    [MaxLength(2000)] string? ErrorMessage);
